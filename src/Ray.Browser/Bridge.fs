namespace Ray.Browser

open System
open System.Buffers.Binary
open System.IO
open System.IO.Pipes
open System.Security.Cryptography
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Ray.Core

[<CLIMutable>]
type BrowserRequest =
    { Version: int
      Action: string
      Url: string
      FileName: string
      Protocol: string
      Cookie: string
      Referer: string
      UserAgent: string
      Authorization: string }

[<CLIMutable>]
type BrowserReply =
    { Ok: bool
      Error: string
      Url: string
      Text: string }

[<CLIMutable>]
type PipeRequest = { Origin: string; Request: BrowserRequest }

[<CLIMutable>]
type BridgeConfiguration = { Origins: string array; ProtectedKey: byte array }

module Bridge =
    let private json = JsonSerializerOptions(JsonSerializerDefaults.Web, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
    let private frameLimit = 960 * 1024
    let private nonceLength = 32
    let private pipeInstances = 4
    let private pipeOptions = PipeOptions.Asynchronous ||| PipeOptions.CurrentUserOnly
    let private keyPurpose = "browser/bridge"
    let private configurationName = "browser-bridge.json"
    let pipeName directory =
        let path = Path.GetFullPath directory |> Path.TrimEndingDirectorySeparator
        let identity = if OperatingSystem.IsWindows() then path.ToUpperInvariant() else path
        let hash = Encoding.UTF8.GetBytes identity |> SHA256.HashData |> Convert.ToHexString
        $"Skymly.Ray.Browser.v1.{hash.Substring(0, 24)}"

    let failure message =
        { Ok = false; Error = message; Url = null; Text = null }

    let accepted =
        { Ok = true; Error = null; Url = null; Text = null }

    let isExtensionId (extensionId: string) =
        not (isNull extensionId)
        && extensionId.Length = 32
        && (extensionId |> Seq.forall (fun c -> c >= 'a' && c <= 'p'))

    let extensionOrigin id = $"chrome-extension://{id}/"

    let originAllowed (origins: string array) origin =
        not (isNull origins)
        && (origins |> Array.exists (fun allowed -> String.Equals(allowed, origin, StringComparison.Ordinal)))

    let readConfiguration directory =
        try
            let path = Path.Combine(directory, configurationName)
            let config = File.ReadAllBytes path |> fun bytes -> JsonSerializer.Deserialize<BridgeConfiguration>(ReadOnlySpan<byte>(bytes), json)
            let key = UserSecrets.unprotect keyPurpose config.ProtectedKey
            if key.Length = nonceLength then Some(config.Origins, key) else None
        with _ ->
            None

    let configure directory (extensionIds: string array) =
        if Array.isEmpty extensionIds || not (Array.forall isExtensionId extensionIds) then
            invalidArg (nameof extensionIds) "扩展 ID 必须是由 a 到 p 组成的 32 个小写字母。"

        Directory.CreateDirectory directory |> ignore
        let key =
            match readConfiguration directory with
            | Some(_, saved) -> saved
            | None -> RandomNumberGenerator.GetBytes nonceLength

        let config =
            { Origins = extensionIds |> Array.distinct |> Array.map extensionOrigin
              ProtectedKey = UserSecrets.protect keyPurpose key }

        let path = Path.Combine(directory, configurationName)
        let temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp"
        try
            File.WriteAllBytes(temporary, JsonSerializer.SerializeToUtf8Bytes(config, json))
            File.Move(temporary, path, true)
        finally
            File.Delete temporary

    let readFrame<'T> (stream: Stream) (ct: CancellationToken) : Task<'T> =
        task {
            let header = Array.zeroCreate<byte> 4
            do! stream.ReadExactlyAsync(header.AsMemory(), ct)
            let length = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan())

            if length <= 0 || length > frameLimit then
                raise (InvalidDataException("浏览器消息大小无效。"))

            let payload = Array.zeroCreate<byte> length
            do! stream.ReadExactlyAsync(payload.AsMemory(), ct)
            return JsonSerializer.Deserialize<'T>(ReadOnlySpan<byte>(payload), json)
        }

    let writeFrame (stream: Stream) (value: 'T) (ct: CancellationToken) =
        task {
            let payload = JsonSerializer.SerializeToUtf8Bytes(value, json)

            if payload.Length > frameLimit then
                raise (InvalidDataException("浏览器消息过大。"))

            let header = Array.zeroCreate<byte> 4
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(), payload.Length)
            do! stream.WriteAsync(header.AsMemory(), ct)
            do! stream.WriteAsync(payload.AsMemory(), ct)
            do! stream.FlushAsync ct
        }

    let private readNonce (stream: Stream) (ct: CancellationToken) =
        task {
            let nonce = Array.zeroCreate<byte> nonceLength
            do! stream.ReadExactlyAsync(nonce.AsMemory(), ct)
            return nonce
        }

    let private proof role (key: byte array) clientNonce serverNonce =
        HMACSHA256.HashData(key, Array.concat [ [| role |]; clientNonce; serverNonce ])

    let private matches (first: byte array) (second: byte array) =
        CryptographicOperations.FixedTimeEquals(first.AsSpan(), second.AsSpan())

    let private authenticateServer (stream: Stream) key (ct: CancellationToken) =
        task {
            let clientNonce = RandomNumberGenerator.GetBytes nonceLength
            do! stream.WriteAsync(clientNonce.AsMemory(), ct)
            let! serverNonce = readNonce stream ct
            let! serverProof = readNonce stream ct

            if not (matches serverProof (proof 1uy key clientNonce serverNonce)) then
                raise (UnauthorizedAccessException())

            do! stream.WriteAsync((proof 2uy key clientNonce serverNonce).AsMemory(), ct)
        }

    let private authenticateClient (stream: Stream) key (ct: CancellationToken) =
        task {
            let! clientNonce = readNonce stream ct
            let serverNonce = RandomNumberGenerator.GetBytes nonceLength
            let response = Array.append serverNonce (proof 1uy key clientNonce serverNonce)
            do! stream.WriteAsync(response.AsMemory(), ct)
            let! clientProof = readNonce stream ct
            return matches clientProof (proof 2uy key clientNonce serverNonce)
        }

    let parseSource (request: BrowserRequest) =
        match Uri.TryCreate(request.Url, UriKind.Absolute) with
        | true, uri when (uri.Scheme = "http" || uri.Scheme = "https") && uri.Host <> "" && uri.UserInfo = "" ->
            let context =
                { RequestContext.empty with
                    Cookie = request.Cookie
                    Referer = request.Referer
                    UserAgent = request.UserAgent
                    Authorization = request.Authorization }

            match RequestContext.validate context with
            | Error error -> Error error
            | Ok valid ->
                let fileName =
                    if String.IsNullOrWhiteSpace request.FileName then None
                    else Some(FileNames.sanitize request.FileName)

                match request.Protocol with
                | "http" -> Ok(uri.AbsoluteUri, Http, fileName, valid)
                | "hls" -> Ok(uri.AbsoluteUri, Hls, fileName, valid)
                | null
                | "" ->
                    let protocol = if ProtocolDetect.fromUrl uri.AbsoluteUri = Hls then Hls else Http
                    Ok(uri.AbsoluteUri, protocol, fileName, valid)
                | _ -> Error "浏览器提交的下载协议无效。"
        | _ -> Error "浏览器只可提交 HTTP 或 HTTPS 下载链接。"

    let private respond (config: unit -> (string array * byte array) option) handler (stream: Stream) ct =
        task {
            match config () with
            | None -> ()
            | Some(origins, key) ->
                let! authenticated = authenticateClient stream key ct

                if authenticated then
                    let! message = readFrame<PipeRequest> stream ct
                    let! reply =
                        if isNull (box message) || not (originAllowed origins message.Origin) then
                            Task.FromResult(failure "此扩展未获 Ray 授权。")
                        elif isNull (box message.Request) || message.Request.Version <> 1 then
                            Task.FromResult(failure "Ray 浏览器桥接协议版本无效。")
                        else
                            handler message.Request ct

                    try
                        do! writeFrame stream reply ct
                    with :? InvalidDataException ->
                        do! writeFrame stream (failure "播放列表过大，无法返回给浏览器。") ct
        }

    let listen pipeName config handler (ct: CancellationToken) =
        let serve () =
            task {
                while not ct.IsCancellationRequested do
                    use pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, pipeInstances, PipeTransmissionMode.Byte, pipeOptions)

                    try
                        do! pipe.WaitForConnectionAsync ct
                        use timeout = CancellationTokenSource.CreateLinkedTokenSource ct
                        timeout.CancelAfter(TimeSpan.FromSeconds 25.0)
                        do! respond config handler pipe timeout.Token
                    with
                    | :? OperationCanceledException
                    | :? InvalidDataException
                    | :? IOException
                    | :? JsonException
                    | :? UnauthorizedAccessException -> ()
            }

        Task.WhenAll(Array.init pipeInstances (fun _ -> serve () :> Task))

    let send pipeName key origin request (ct: CancellationToken) =
        task {
            use pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, pipeOptions)
            try
                do! pipe.ConnectAsync(1500, ct)
                do! authenticateServer pipe key ct
                do! writeFrame pipe { Origin = origin; Request = request } ct
                return! readFrame<BrowserReply> pipe ct
            with
            | :? TimeoutException -> return failure "无法连接 Ray，请先打开 Ray 桌面应用。"
            | :? OperationCanceledException -> return failure "Ray 响应超时，请检查桌面应用。"
            | :? UnauthorizedAccessException -> return failure "无法验证 Ray 桌面应用。"
            | :? InvalidDataException
            | :? IOException
            | :? JsonException -> return failure "Ray 浏览器桥接连接已断开。"
        }
