module Ray.Tests.HttpTests

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Xunit
open Ray.Core
open Ray.Engine
open Ray.Hls
open Ray.Http

type private Request =
    { Target: string
      Headers: Map<string, string> }

type private Response =
    { Status: string
      Headers: string list
      Body: byte[] }

type private LoopbackServer(respond: Request -> Response) =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    let cts = new CancellationTokenSource()
    let requests = ConcurrentQueue<Request>()
    let mutable worker = Task.CompletedTask

    let rec readHeaders (reader: StreamReader) (acc: string list) =
        let line = reader.ReadLine()

        if isNull line || line.Length = 0 then
            List.rev acc
        else
            readHeaders reader (line :: acc)

    let handle (client: Sockets.TcpClient) =
        use client = client
        use stream = client.GetStream()
        use reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true)
        let headers = readHeaders reader []

        match headers with
        | line :: headers ->
            let request =
                { Target = line.Split(' ')[1]
                  Headers =
                    headers
                    |> List.map (fun value ->
                        let separator = value.IndexOf ':'
                        value.Substring(0, separator).ToLowerInvariant(), value.Substring(separator + 1).Trim())
                    |> Map.ofList }

            requests.Enqueue request
            let response = respond request
            let head =
                [ $"HTTP/1.1 {response.Status}"
                  $"Content-Length: {response.Body.Length}"
                  "Connection: close"
                  yield! response.Headers
                  ""
                  "" ]
                |> String.concat "\r\n"
                |> Encoding.ASCII.GetBytes

            stream.Write(head, 0, head.Length)
            stream.Write(response.Body, 0, response.Body.Length)
            stream.Flush()
        | [] -> ()

    member _.Start() =
        listener.Start()
        worker <-
            task {
                while not cts.IsCancellationRequested do
                    try
                        let! client = listener.AcceptTcpClientAsync cts.Token
                        Task.Run(fun () -> handle client) |> ignore
                    with
                    | :? OperationCanceledException -> ()
                    | _ -> ()
            }

        let ep = listener.LocalEndpoint :?> IPEndPoint
        $"http://127.0.0.1:{ep.Port}"

    member _.Requests = requests.ToArray()

    member _.Dispose() =
        cts.Cancel()
        listener.Stop()
        worker.GetAwaiter().GetResult()
        cts.Dispose()

    interface IDisposable with
        member this.Dispose() = this.Dispose()

let private reply status headers body =
    { Status = status; Headers = headers; Body = body }

let private redirect location = reply "302 Found" [ $"Location: {location}" ] [||]
let private ok body = reply "200 OK" [] body
let private notFound = reply "404 Not Found" [] [||]

let private rangeResponse (payload: byte[]) (request: Request) =
    let headers = [ "Accept-Ranges: bytes"; "Content-Disposition: attachment; filename=\"blob.bin\"" ]

    match request.Headers.TryFind "range" with
    | Some range ->
        let bounds = range.Substring("bytes=".Length).Split('-')
        let first = int bounds[0]
        let last = if bounds[1] = "" then payload.Length - 1 else int bounds[1]
        reply "206 Partial Content" ($"Content-Range: bytes {first}-{last}/{payload.Length}" :: headers) payload[first..last]
    | None -> reply "200 OK" headers payload

let private download url protocol fileName context =
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    let db = Path.Combine(tmp, "ray.db")
    let destDir = Path.Combine(tmp, "downloads")
    try
        use http = RequestTransport.CreateClient()
        use store = new TaskStore(db)
        let settings =
            { EngineSettings.defaults with
                SaveDirectory = destDir
                ConnectionsPerTask = 4
                ChunkSizeBytes = 64_000
                MaxRetries = 0 }

        use manager = new DownloadManager(settings, store, http)
        manager.Register(Http, HttpDownload.start)
        manager.Register(Hls, HlsDownload.start)
        let info = manager.Add(url, destDir, protocol = protocol, requestContext = context, ?fileName = fileName)
        let stopwatch = Diagnostics.Stopwatch.StartNew()

        let rec wait () =
            match manager.Snapshot() |> List.find (fun info' -> info'.Id = info.Id) with
            | info' when info'.State = Completed -> info'
            | info' when info'.State = Failed -> failwith (defaultArg info'.Error "下载失败")
            | _ when stopwatch.Elapsed >= TimeSpan.FromSeconds 10.0 -> failwith "下载超时"
            | _ ->
                Thread.Sleep 10
                wait ()

        let doneInfo = wait ()
        doneInfo.FileName, File.ReadAllBytes doneInfo.SavePath
    finally
        use connection = new SqliteConnection($"Data Source={db}")
        SqliteConnection.ClearPool connection
        if Directory.Exists tmp then Directory.Delete(tmp, true)

let private browserContext origin =
    { RequestContext.empty with
        Cookie = "session=ray-test"
        Referer = origin + "/watch?token=ray-test"
        UserAgent = "RayBrowserTest/1.0"
        Authorization = "Bearer ray-test" }

let private checkSensitiveHeaders context (request: Request) =
    Assert.Equal(Some context.Cookie, request.Headers.TryFind "cookie")
    Assert.Equal(Some context.Referer, request.Headers.TryFind "referer")
    Assert.Equal(Some context.Authorization, request.Headers.TryFind "authorization")

let private checkNoSensitiveHeaders (request: Request) =
    Assert.False(request.Headers.ContainsKey "cookie")
    Assert.False(request.Headers.ContainsKey "referer")
    Assert.False(request.Headers.ContainsKey "authorization")

[<Fact>]
let ``request context rejects header injection and hides values in diagnostic formatting`` () =
    let context = { RequestContext.empty with Cookie = "cookie-value"; Authorization = "Bearer ray-test" }
    Assert.DoesNotContain("ray-test", context.ToString())
    Assert.DoesNotContain("cookie-value", sprintf "%A" context)
    match RequestContext.validate { context with Cookie = "session=ok\r\nX-Injected: value" } with
    | Error _ -> ()
    | Ok _ -> failwith "Cookie accepted a line break"

[<Fact>]
let ``range download matches source hash`` () =
    let payload = Array.init 200_000 (fun i -> byte (i % 251))
    use server = new LoopbackServer(rangeResponse payload)
    let origin = server.Start()
    let _, bytes = download (origin + "/file.bin") Http None RequestContext.empty
    Assert.Equal(payload.Length, bytes.Length)
    Assert.Equal<byte>(SHA256.HashData payload, SHA256.HashData bytes)

[<Fact>]
let ``same origin redirects preserve browser headers in probe and every range`` () =
    let payload = Array.init 150_000 (fun i -> byte (i % 251))
    use server = new LoopbackServer(fun request ->
        if request.Target = "/start" then redirect "/file.bin" else rangeResponse payload request)
    let origin = server.Start()
    let context = browserContext origin
    let file, bytes = download (origin + "/start") Http (Some "browser-name.bin") context

    Assert.Equal("browser-name.bin", file)
    Assert.Equal<byte>(payload, bytes)
    Assert.Equal(5, server.Requests.Length)
    for request in server.Requests do
        checkSensitiveHeaders context request
        Assert.Equal(Some context.UserAgent, request.Headers.TryFind "user-agent")
        Assert.True(request.Headers.ContainsKey "range")

[<Fact>]
let ``cross origin redirect strips secrets through return hop and download ranges`` () =
    let payload = Array.init 100_000 (fun i -> byte (i % 71))
    let mutable foreignOrigin = ""
    use server = new LoopbackServer(fun request ->
        if request.Target = "/start" then redirect (foreignOrigin + "/redirect")
        else rangeResponse payload request)
    let origin = server.Start()
    use foreign = new LoopbackServer(fun _ -> redirect (origin + "/file.bin"))
    foreignOrigin <- foreign.Start()
    let context = browserContext origin
    let _, bytes = download (origin + "/start") Http None context

    Assert.Equal<byte>(payload, bytes)
    Assert.Single(foreign.Requests) |> checkNoSensitiveHeaders
    Assert.Equal(4, server.Requests.Length)
    checkSensitiveHeaders context server.Requests[0]
    server.Requests |> Array.skip 1 |> Array.iter checkNoSensitiveHeaders

[<Fact>]
let ``site and task proxy credentials are handled independently`` () =
    let userHeader user password =
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(user + ":" + password))

    let data = Encoding.UTF8.GetBytes "through proxy"
    use proxy = new LoopbackServer(fun request ->
        if request.Headers.TryFind "proxy-authorization" = Some(userHeader "proxy-user" "proxy-pass") then
            ok data
        else
            reply "407 Proxy Authentication Required" [ "Proxy-Authenticate: Basic realm=\"ray-test\"" ] [||])
    let proxyUrl = proxy.Start()
    let context =
        { RequestContext.empty with
            Username = "site-user"
            Password = "site-pass"
            ProxyUrl = proxyUrl
            ProxyUsername = "proxy-user"
            ProxyPassword = "proxy-pass" }

    let _, bytes = download "http://ray-proxy-test.invalid/document.bin" Http None context

    Assert.Equal<byte>(data, bytes)
    Assert.True(proxy.Requests.Length >= 2)
    for request in proxy.Requests do
        Assert.Equal("http://ray-proxy-test.invalid/document.bin", request.Target)
        Assert.Equal(Some(userHeader "site-user" "site-pass"), request.Headers.TryFind "authorization")
    Assert.Equal(Some(userHeader "proxy-user" "proxy-pass"), proxy.Requests[proxy.Requests.Length - 1].Headers.TryFind "proxy-authorization")

[<Fact>]
let ``selected HLS quality downloads only its playlist key and segments with scoped headers`` () =
    let encode (text: string) = Encoding.UTF8.GetBytes text
    let key = Array.init 16 (fun i -> byte (i + 13))
    let first = encode "selected 360p content"
    let second = encode " and CDN content"
    let encrypt bytes =
        use aes = Aes.Create()
        aes.Key <- key
        aes.EncryptCbc(bytes, Array.zeroCreate 16, PaddingMode.PKCS7)

    use cdn = new LoopbackServer(fun _ -> ok (encrypt second))
    let cdnOrigin = cdn.Start()
    let master = "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=200000,RESOLUTION=640x360\n360.m3u8\n#EXT-X-STREAM-INF:BANDWIDTH=800000,RESOLUTION=1920x1080\n1080.m3u8"
    let selected = $"#EXTM3U\n#EXT-X-KEY:METHOD=AES-128,URI=\"key.bin\",IV=0x00000000000000000000000000000000\n#EXTINF:4,\n360.ts\n#EXTINF:4,\n{cdnOrigin}/cdn.ts\n#EXT-X-ENDLIST"
    use server = new LoopbackServer(fun request ->
        match request.Target with
        | "/master.m3u8" -> redirect "/vod/master.m3u8"
        | "/vod/master.m3u8" -> ok (encode master)
        | "/vod/360.m3u8" -> ok (encode selected)
        | "/vod/key.bin" -> ok key
        | "/vod/360.ts" -> ok (encrypt first)
        | _ -> notFound)
    let origin = server.Start()
    let context = { browserContext origin with HlsVariantUrl = origin + "/vod/360.m3u8" }
    let url = origin + "/master.m3u8"

    use shared = RequestTransport.CreateClient()
    let effective, body = HlsDownload.inspect shared url context CancellationToken.None |> fun work -> work.GetAwaiter().GetResult()
    Assert.Equal(Uri(origin + "/vod/master.m3u8"), effective)
    Assert.Equal(master, body)

    let file, bytes = download url Hls (Some "360p.ts") context

    Assert.Equal("360p.ts", file)
    Assert.Equal<byte>(Array.append first second, bytes)
    let paths = server.Requests |> Array.map (fun request -> request.Target)
    Assert.Contains("/vod/360.m3u8", paths)
    Assert.DoesNotContain("/vod/1080.m3u8", paths)
    Assert.Single(paths |> Array.filter ((=) "/vod/key.bin")) |> ignore
    server.Requests |> Array.iter (checkSensitiveHeaders context)
    Assert.Single(cdn.Requests) |> checkNoSensitiveHeaders

    let directContext = { context with HlsVariantUrl = "" }
    let directFile, directBytes = download (origin + "/vod/360.m3u8") Hls (Some "browser-360p.ts") directContext
    Assert.Equal("browser-360p.ts", directFile)
    Assert.Equal<byte>(bytes, directBytes)
