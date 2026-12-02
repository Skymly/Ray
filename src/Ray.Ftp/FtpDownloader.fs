namespace Ray.Ftp

open System
open System.Globalization
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open Ray.Core
open Ray.Core.Chunks
open Ray.Engine

exception private RestartUnsupported

// Binary passive FTP. Never expose control responses containing credentials.
// The data connection targets the control server's IP, even with PASV.
type private FtpConnection(client: TcpClient, path: string) =
    let stream = client.GetStream()
    let reader = new StreamReader(stream, Encoding.UTF8, false, 1024, true)
    let writer = new StreamWriter(stream, UTF8Encoding(false), 1024, true, AutoFlush = true, NewLine = "\r\n")

    let read (ct: CancellationToken) = task {
        use timeout = CancellationTokenSource.CreateLinkedTokenSource ct
        timeout.CancelAfter(TimeSpan.FromSeconds 30.)
        let! first = reader.ReadLineAsync timeout.Token
        if isNull first || first.Length < 3 || first.Length > 8192 then
            raise (RequestFailure("FTP 控制响应无效", false))
        let code =
            match Int32.TryParse(first.Substring(0, 3)) with
            | true, value -> value
            | _ -> raise (RequestFailure("FTP 状态码无效", false))
        if first.Length > 3 && first[3] = '-' then
            let mutable doneReading = false
            let mutable lines = 0
            while not doneReading do
                let! line = reader.ReadLineAsync timeout.Token
                if isNull line || line.Length > 8192 || lines >= 100 then
                    raise (RequestFailure("FTP 多行响应无效", false))
                lines <- lines + 1
                doneReading <- line.StartsWith($"{code} ", StringComparison.Ordinal)
        return code, (if first.Length > 4 then first.Substring 4 else "")
    }
    let send (command: string) ct = task {
        if command |> Seq.exists (fun c -> c = '\r' || c = '\n' || c = '\000') then
            invalidArg "command" "FTP 路径或凭据含有无效字符"
        do! writer.WriteLineAsync(command.AsMemory(), ct)
        return! read ct
    }
    let require expected (code, _) =
        if code = 530 then raise (RequestFailure("FTP 登录失败，请检查用户名和密码", false))
        elif not (List.contains code expected) then
            raise (RequestFailure($"FTP 请求失败（{code}），请检查文件路径和服务器状态", code >= 400 && code < 500))

    member _.Login(context: RequestContext, ct) = task {
        let! greeting = read ct
        require [ 220 ] greeting
        let user = if context.Username = "" then "anonymous" else context.Username
        let password = if context.Username = "" then "ray@localhost" else context.Password
        let! reply = send ("USER " + user) ct
        if fst reply = 331 then
            let! login = send ("PASS " + password) ct
            require [ 230 ] login
        else require [ 230 ] reply
        let! binary = send "TYPE I" ct
        require [ 200 ] binary
        let! _ = send "OPTS UTF8 ON" ct
        return ()
    }

    member _.Metadata(ct) = task {
        let! sizeCode, sizeText = send ("SIZE " + path) ct
        if sizeCode = 530 then require [ 213 ] (sizeCode, "")
        let length =
            match Int64.TryParse(sizeText, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, value when sizeCode = 213 && value >= 0L -> Some value
            | _ -> None
        let! dateCode, dateText = send ("MDTM " + path) ct
        let identity =
            match length with
            | Some size when dateCode = 213 && Regex.IsMatch(dateText, @"^\d{14}(\.\d+)?$") -> Some("ftp:" + dateText, size)
            | _ -> None
        return length, identity
    }

    member _.OpenRead(offset: int64, ct: CancellationToken) = task {
        let! code, text = send "EPSV" ct
        let! port = task {
            if code = 229 then
                let value = Regex.Match(text, @"\(\|\|\|(\d+)\|\)")
                if not value.Success then return raise (RequestFailure("FTP EPSV 响应无效", false))
                else return Int32.Parse value.Groups[1].Value
            else
                let! passiveCode, passive = send "PASV" ct
                require [ 227 ] (passiveCode, "")
                let parts = Regex.Match(passive, @"\((\d+),(\d+),(\d+),(\d+),(\d+),(\d+)\)")
                if not parts.Success then return raise (RequestFailure("FTP PASV 响应无效", false))
                else return (Int32.Parse parts.Groups[5].Value) * 256 + Int32.Parse parts.Groups[6].Value
        }
        if port < 1 || port > 65535 then raise (RequestFailure("FTP 数据端口无效", false))
        if offset > 0L then
            let! restart, _ = send $"REST {offset}" ct
            if restart <> 350 then raise RestartUnsupported
        let remote = client.Client.RemoteEndPoint :?> IPEndPoint
        let address = if remote.Address.IsIPv4MappedToIPv6 then remote.Address.MapToIPv4() else remote.Address
        let data = new TcpClient(address.AddressFamily)
        try
            do! data.ConnectAsync(address, port, ct)
            let! transfer = send ("RETR " + path) ct
            require [ 125; 150 ] transfer
            return data
        with ex ->
            data.Dispose()
            return raise ex
    }

    member _.Complete(ct) = task {
        let! completed = read ct
        require [ 226; 250 ] completed
    }

    static member Connect(url: string, context, ct: CancellationToken) = task {
        let uri = Uri url
        let client = new TcpClient()
        try
            do! client.ConnectAsync(uri.IdnHost, uri.Port, ct)
            let connection = new FtpConnection(client, Uri.UnescapeDataString uri.AbsolutePath)
            try
                do! connection.Login(context, ct)
                return connection
            with ex ->
                (connection :> IDisposable).Dispose()
                return raise ex
        with ex ->
            client.Dispose()
            return raise ex
    }

    interface IDisposable with
        member _.Dispose() =
            writer.Dispose()
            reader.Dispose()
            client.Dispose()

module FtpDownload =
    let start (ctx: SessionContext) : Task = task {
        let dest = ctx.ResolveDestination(FileNames.fromUrl ctx.Info.Url)
        ctx.Sink.SetSavePath dest
        ctx.Sink.SetConnections 1
        do! ctx.Gate.WaitAsync ctx.Ct
        try
            let mutable finished = false
            let mutable fullDownload = false
            let mutable attempts = 0
            while not finished do
                use! connection = FtpConnection.Connect(ctx.Info.Url, ctx.RequestContext, ctx.Ct)
                let! total, identity = connection.Metadata ctx.Ct
                total |> Option.iter ctx.Sink.SetTotal
                let prefix =
                    ctx.Store.LoadChunks ctx.Info.Id
                    |> List.tryFind (fun chunk -> chunk.Offset = 0L && chunk.Completed)
                    |> Option.map _.Length |> Option.defaultValue 0L
                let canResume =
                    not fullDownload && identity.IsSome && ctx.Store.LoadHttpSource ctx.Info.Id = identity
                    && File.Exists dest && total = Some(FileInfo(dest).Length)
                    && prefix > 0L && prefix <= defaultArg total 0L
                let offset = if canResume then prefix else 0L
                if not canResume then
                    ctx.Store.SaveChunks(ctx.Info.Id, [])
                    use reset = new DiskWriter(dest, None)
                    reset.SetLength 0L
                    reset.Flush()
                ctx.Store.SaveHttpSource(ctx.Info.Id, identity)
                ctx.Sink.SetDownloaded offset
                use writer = new DiskWriter(dest, total)
                try
                    use! data = connection.OpenRead(offset, ctx.Ct)
                    use stream = data.GetStream()
                    let buffer = Array.zeroCreate<byte> 32_768
                    let mutable written = offset
                    let mutable reading = true
                    while reading do
                        let! count = stream.ReadAsync(buffer.AsMemory(), ctx.Ct)
                        if count = 0 then reading <- false
                        else
                            do! ctx.Limiter.WaitAsync(count, ctx.Ct)
                            do! writer.WriteAsync(written, ReadOnlyMemory(buffer, 0, count), ctx.Ct)
                            written <- written + int64 count
                            writer.Flush()
                            if identity.IsSome && written <= defaultArg total 0L then
                                let chunks: Chunks.Chunk list =
                                    [ { Index = 0; Offset = 0L; Length = written; Completed = true }
                                      if written < total.Value then
                                          { Index = 1; Offset = written; Length = total.Value - written; Completed = false } ]
                                ctx.Store.SaveChunks(ctx.Info.Id, chunks)
                            ctx.Sink.AddBytes(int64 count)
                    do! connection.Complete ctx.Ct
                    if total |> Option.exists ((<>) written) then
                        raise (RequestFailure("FTP 文件长度与服务器状态不一致", true))
                    writer.SetLength written
                    writer.Flush()
                    let! _, after = connection.Metadata ctx.Ct
                    if identity.IsSome && after <> identity then
                        if attempts >= 2 then raise (RequestFailure("FTP 文件在下载期间持续变化", false))
                        ctx.Store.SaveChunks(ctx.Info.Id, [])
                        fullDownload <- true
                        attempts <- attempts + 1
                    else
                        ctx.Sink.SetTotal written
                        finished <- true
                with
                | RestartUnsupported when offset > 0L ->
                    ctx.Store.SaveChunks(ctx.Info.Id, [])
                    fullDownload <- true
                | :? IOException when attempts < ctx.Settings.MaxRetries && not ctx.Ct.IsCancellationRequested ->
                    attempts <- attempts + 1
                    do! Task.Delay(300, ctx.Ct)
        finally
            ctx.Gate.Release() |> ignore
            ctx.Sink.SetConnections 0
    }
