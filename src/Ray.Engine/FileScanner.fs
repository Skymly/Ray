namespace Ray.Engine

open System
open System.Diagnostics
open System.IO
open System.Text
open System.Text.Json
open System.Threading

[<CLIMutable>]
type ScannerSettings =
    { Enabled: bool
      Executable: string
      Arguments: string array
      ThreatExitCodes: int array
      TimeoutSeconds: int }

[<CLIMutable>]
type ScanOutcome =
    { Status: string
      Message: string
      ScannedAt: DateTimeOffset }

module FileScanner =
    let defaults =
        { Enabled = false; Executable = ""; Arguments = [| "{file}" |]; ThreatExitCodes = [| 1 |]; TimeoutSeconds = 300 }

    let validate settings =
        if isNull settings.Arguments || isNull settings.ThreatExitCodes || settings.TimeoutSeconds < 1 || settings.TimeoutSeconds > 3600 then
            invalidArg "scanner" "扫描参数无效，超时范围为 1–3600 秒"
        if settings.Enabled && String.IsNullOrWhiteSpace settings.Executable then
            invalidArg "scanner" "启用扫描时必须填写本地扫描器路径"
        if settings.ThreatExitCodes |> Array.contains 0 then
            invalidArg "scanner" "退出码 0 保留为扫描通过"
        settings

    let load (store: TaskStore) =
        try
            store.ReadPreference "scanner"
            |> Option.map (fun json -> JsonSerializer.Deserialize<ScannerSettings> json |> validate)
            |> Option.defaultValue defaults
        // A damaged saved configuration must not silently disable scanning.
        with _ -> { defaults with Enabled = true }

    let outcome status message = { Status = status; Message = message; ScannedAt = DateTimeOffset.UtcNow }

    let scan settings (path: string) (ct: CancellationToken) = task {
        try
            validate settings |> ignore
            if not (File.Exists path || Directory.Exists path) then
                return outcome "failed" "扫描器执行失败：下载文件已不存在"
            else
                let start = ProcessStartInfo(settings.Executable, UseShellExecute = false, CreateNoWindow = true,
                                              RedirectStandardOutput = true, RedirectStandardError = true)
                let mutable includesPath = false
                for argument in settings.Arguments do
                    if argument.Contains("{file}", StringComparison.Ordinal) then includesPath <- true
                    start.ArgumentList.Add(argument.Replace("{file}", path, StringComparison.Ordinal))
                if not includesPath then start.ArgumentList.Add path
                use scannerProcess = new Process(StartInfo = start)
                if not (scannerProcess.Start()) then
                    return outcome "failed" "扫描器执行失败：无法启动进程"
                else
                    let drain (reader: StreamReader) = task {
                        let buffer = Array.zeroCreate<char> 1024
                        let captured = StringBuilder()
                        let mutable reading = true
                        while reading do
                            let! count = reader.ReadAsync(buffer.AsMemory())
                            if count = 0 then reading <- false
                            elif captured.Length < 2048 then captured.Append(buffer, 0, min count (2048 - captured.Length)) |> ignore
                        return captured.ToString()
                    }
                    let stdout = drain scannerProcess.StandardOutput
                    let stderr = drain scannerProcess.StandardError
                    use timeout = CancellationTokenSource.CreateLinkedTokenSource ct
                    timeout.CancelAfter(TimeSpan.FromSeconds(float settings.TimeoutSeconds))
                    let mutable timedOut = false
                    try
                        do! scannerProcess.WaitForExitAsync timeout.Token
                    with :? OperationCanceledException ->
                        timedOut <- true
                        try if not scannerProcess.HasExited then scannerProcess.Kill(true) with :? InvalidOperationException -> ()
                        do! scannerProcess.WaitForExitAsync()
                    let! _ = stdout
                    let! _ = stderr
                    ct.ThrowIfCancellationRequested()
                    if timedOut then return outcome "failed" "扫描器执行失败：运行超时"
                    elif scannerProcess.ExitCode = 0 then return outcome "passed" "扫描通过"
                    elif settings.ThreatExitCodes |> Array.contains scannerProcess.ExitCode then
                        return outcome "threat" $"发现威胁（扫描器退出码 {scannerProcess.ExitCode}）"
                    else return outcome "failed" $"扫描器执行失败（退出码 {scannerProcess.ExitCode}）"
        with
        | :? OperationCanceledException as error -> return raise error
        | _ -> return outcome "failed" "扫描器执行失败：无法启动或访问扫描器，请检查路径和参数"
    }
