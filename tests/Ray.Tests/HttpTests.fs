module Ray.Tests.HttpTests

open System
open System.Collections.Concurrent
open System.IO
open System.IO.Compression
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

type private LoopbackServer(respond: Request -> Response, ?writeBody: NetworkStream -> Request -> byte[] -> unit) =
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
            match writeBody with
            | Some write -> write stream request response.Body
            | None -> stream.Write(response.Body, 0, response.Body.Length)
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
    let tag = Convert.ToHexString(SHA256.HashData payload)
    let headers = [ $"ETag: \"{tag}\""; "Accept-Ranges: bytes"; "Content-Disposition: attachment; filename=\"blob.bin\"" ]

    match request.Headers.TryFind "range" with
    | Some range ->
        let bounds = range.Substring("bytes=".Length).Split('-')
        let first = int bounds[0]
        let last = if bounds[1] = "" then payload.Length - 1 else int bounds[1]
        reply "206 Partial Content" ($"Content-Range: bytes {first}-{last}/{payload.Length}" :: headers) payload[first..last]
    | None -> reply "200 OK" headers payload

let private downloadResult url protocol fileName context expectedHash =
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
        let info = manager.Add(url, destDir, protocol = protocol, requestContext = context, ?fileName = fileName, ?expectedSha256 = expectedHash)
        let stopwatch = Diagnostics.Stopwatch.StartNew()

        let rec wait () =
            match manager.Snapshot() |> List.find (fun info' -> info'.Id = info.Id) with
            | info' when info'.State = Completed -> info'
            | info' when info'.State = Failed -> info'
            | _ when stopwatch.Elapsed >= TimeSpan.FromSeconds 10.0 -> failwith "下载超时"
            | _ ->
                Thread.Sleep 10
                wait ()

        let doneInfo = wait ()
        doneInfo, (if File.Exists doneInfo.SavePath then File.ReadAllBytes doneInfo.SavePath else [||])
    finally
        use connection = new SqliteConnection($"Data Source={db}")
        SqliteConnection.ClearPool connection
        if Directory.Exists tmp then Directory.Delete(tmp, true)

let private download url protocol fileName context =
    let info, bytes = downloadResult url protocol fileName context None
    Assert.True(info.State = Completed, defaultArg info.Error "下载失败")
    info.FileName, bytes

[<Fact>]
let ``idle connection takes an unwritten range from slow connection`` () =
    let payload = Array.init 128_000 (fun index -> byte (index % 251))
    use splitRequested = new ManualResetEventSlim(false)
    use slowStarted = new ManualResetEventSlim(false)
    let mutable splitObserved = false
    use server =
        new LoopbackServer(
            (fun request ->
                match request.Headers.TryFind "range" with
                | Some value when value <> "bytes=0-0" && value <> "bytes=0-63999" && value <> "bytes=64000-127999" ->
                    splitRequested.Set()
                | _ -> ()
                rangeResponse payload request),
            writeBody = (fun stream request body ->
                if request.Headers.TryFind "range" = Some "bytes=0-63999" then
                    stream.Write(body, 0, 1024)
                    slowStarted.Set()
                    splitObserved <- splitRequested.Wait(TimeSpan.FromSeconds 2.)
                    try stream.Write(body, 1024, body.Length - 1024) with :? IOException -> ()
                else
                    if request.Headers.TryFind "range" = Some "bytes=64000-127999" then
                        slowStarted.Wait(TimeSpan.FromSeconds 2.) |> ignore
                    stream.Write(body, 0, body.Length)))
    let info, actual = downloadResult (server.Start() + "/slow.bin") Http None RequestContext.empty None
    Assert.Equal(Completed, info.State)
    Assert.Equal<byte>(payload, actual)
    Assert.Equal(int64 payload.Length, info.Progress.Downloaded)
    Assert.True(splitObserved, "idle worker did not request any portion of the slow range before it finished")

[<Fact>]
let ``split ranges survive pause and process restart without gaps or double counting`` () =
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    let db = Path.Combine(tmp, "ray.db")
    let payload = Array.init 128_000 (fun index -> byte (index % 251))
    use split = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    let mutable resumed = 0
    use server =
        new LoopbackServer(
            (fun request ->
                match request.Headers.TryFind "range" with
                | Some value when value <> "bytes=0-0" && value <> "bytes=0-63999" && value <> "bytes=64000-127999" ->
                    split.Set()
                | _ -> ()
                rangeResponse payload request),
            writeBody = (fun stream request body ->
                try
                    if Volatile.Read(&resumed) = 0 && request.Headers.TryFind "range" <> Some "bytes=0-0" then
                        stream.Write(body, 0, min 1024 body.Length)
                        release.Wait(TimeSpan.FromSeconds 10.) |> ignore
                        if body.Length > 1024 then stream.Write(body, 1024, body.Length - 1024)
                    else stream.Write(body, 0, body.Length)
                with :? IOException -> ()))
    let url = server.Start() + "/restart.bin"
    let settings = { EngineSettings.defaults with SaveDirectory = tmp; ChunkSizeBytes = 64_000; ConnectionsPerTask = 4 }
    try
        let id =
            use http = RequestTransport.CreateClient()
            use store = new TaskStore(db)
            use manager = new DownloadManager(settings, store, http)
            manager.Register(Http, HttpDownload.start)
            let added = manager.Add(url, tmp)
            Assert.True(split.Wait(TimeSpan.FromSeconds 5.), "a split request must be in flight before pause")
            manager.Pause added.Id
            Assert.True(SpinWait.SpinUntil((fun () -> (Assert.Single(manager.Snapshot())).State = Paused), 5000))
            Volatile.Write(&resumed, 1)
            release.Set()
            added.Id
        use http = RequestTransport.CreateClient()
        use store = new TaskStore(db)
        use manager = new DownloadManager(settings, store, http)
        manager.Register(Http, HttpDownload.start)
        manager.LoadPersisted()
        manager.Resume id
        let current () = Assert.Single(manager.Snapshot())
        Assert.True(SpinWait.SpinUntil((fun () -> (current ()).State = Completed), 5000))
        Assert.Equal(128_000L, (current ()).Progress.Downloaded)
        Assert.Equal<byte>(payload, File.ReadAllBytes (current ()).SavePath)
    finally
        release.Set()
        use connection = new SqliteConnection($"Data Source={db}")
        SqliteConnection.ClearPool connection
        if Directory.Exists tmp then Directory.Delete(tmp, true)

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``expected sha256 determines completion and exposes a mismatch`` valid =
    let payload = Encoding.UTF8.GetBytes "Ray integrity fixture"
    let expected =
        if valid then Convert.ToHexString(SHA256.HashData payload)
        else String.replicate 64 "0"
    use server = new LoopbackServer(rangeResponse payload)
    let info, bytes = downloadResult (server.Start() + "/hash.bin") Http None RequestContext.empty (Some expected)
    Assert.Equal<byte>(payload, bytes)
    if valid then Assert.Equal(Completed, info.State)
    else
        Assert.Equal(Failed, info.State)
        Assert.Contains("SHA-256 校验失败", info.Error.Value)

[<Theory>]
[<InlineData(200)>]
[<InlineData(416)>]
let ``changed source during ranged transfer restarts safely`` status =
    let a = Array.create 128_000 0x41uy
    let b = Array.create 128_000 0x42uy
    let mutable changed = 0
    use server =
        new LoopbackServer(fun request ->
            if request.Headers.TryFind "range" = Some "bytes=0-0" && Volatile.Read(&changed) = 0 then
                rangeResponse a request
            elif Interlocked.Exchange(&changed, 1) = 0 then
                if status = 200 then ok b
                else reply "416 Range Not Satisfiable" [ "Content-Range: bytes */128000" ] [||]
            else rangeResponse b request)
    let _, actual = download (server.Start() + "/changing.bin") Http None RequestContext.empty
    Assert.Equal<byte>(b, actual)

[<Fact>]
let ``incorrect content range cannot complete`` () =
    let payload = Array.create 128_000 0x41uy
    use server =
        new LoopbackServer(fun request ->
            let response = rangeResponse payload request
            if request.Headers.TryFind "range" = Some "bytes=0-0" then response
            else
                { response with
                    Headers = "Content-Range: bytes 1-64000/128000" ::
                              (response.Headers |> List.filter (fun h -> not (h.StartsWith "Content-Range:"))) })
    let info, _ = downloadResult (server.Start() + "/invalid.bin") Http None RequestContext.empty None
    Assert.Equal(Failed, info.State)
    Assert.Contains("Content-Range", info.Error.Value)

let private browserContext origin =
    { RequestContext.empty with
        Cookie = "session=ray-test"
        Referer = origin + "/watch?token=ray-test"
        UserAgent = "RayBrowserTest/1.0"
        Authorization = "Bearer ray-test" }

[<Fact>]
let ``zip preview reads directory ranges and local file with clear corruption result`` () = task {
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory tmp |> ignore
    let path = Path.Combine(tmp, "sample.zip")
    try
        do
            use archive = ZipFile.Open(path, ZipArchiveMode.Create)
            let large = archive.CreateEntry("folder/data.bin", CompressionLevel.NoCompression)
            use stream = large.Open()
            let bytes = Array.init 300_000 (fun index -> byte (index % 251))
            stream.Write(bytes, 0, bytes.Length)
        let commented = File.ReadAllBytes path
        commented[commented.Length - 2] <- 255uy
        commented[commented.Length - 1] <- 255uy
        File.WriteAllBytes(path, Array.append commented (Array.create 65535 0x61uy))
        let payload = File.ReadAllBytes path
        use site = new LoopbackServer(rangeResponse payload)
        use http = RequestTransport.CreateClient()
        let! remote = ZipPreview.remote http (site.Start() + "/sample.zip") RequestContext.empty CancellationToken.None
        let! local = ZipPreview.local path CancellationToken.None
        Assert.Equal(local, remote)
        match remote with
        | Ok entries ->
            let entry = Assert.Single entries
            Assert.Equal("folder/data.bin", entry.Path)
            Assert.Equal(300_000L, entry.Size)
        | Error message -> failwith message
        let bytesRequested =
            site.Requests |> Array.sumBy (fun request ->
                let range = request.Headers["range"].Substring(6).Split('-')
                Int64.Parse(range[1]) - Int64.Parse(range[0]) + 1L)
        Assert.True(bytesRequested < 70_000L, "preview must not download the archive body")
        File.WriteAllText(path, "not a ZIP")
        let! invalid = ZipPreview.local path CancellationToken.None
        match invalid with Error message -> Assert.Contains("ZIP", message) | Ok _ -> failwith "corrupt ZIP was accepted"
        use noRanges = new LoopbackServer(fun _ -> ok payload)
        let! unsupported = ZipPreview.remote http (noRanges.Start() + "/sample.zip") RequestContext.empty CancellationToken.None
        match unsupported with Error message -> Assert.Contains("Range", message) | Ok _ -> failwith "server without ranges was accepted"
    finally
        Directory.Delete(tmp, true)
}

[<Fact>]
let ``crawler bounds loops filters files and rewrites offline relative resources`` () = task {
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    use outside = new LoopbackServer(fun _ -> ok [||])
    let foreign = outside.Start()
    let html text = reply "200 OK" [ "Content-Type: text/html; charset=utf-8" ] (Encoding.UTF8.GetBytes(text: string))
    use site =
        new LoopbackServer(fun request ->
            match request.Target with
            | "/index" -> html $"""<html><head><link rel="stylesheet" href="style.css"></head><body>
                <a href="child/page">child</a><a href="file.pdf">file</a><a href="./file.pdf#duplicate">again</a>
                <a href="{foreign}/outside">outside</a><img src="asset.png"></body></html>"""
            | "/child/page" -> html """<a href="../index">loop</a><a href="../file.pdf">duplicate</a>"""
            | "/style.css" -> reply "200 OK" [ "Content-Type: text/css" ] (Encoding.UTF8.GetBytes "body { background: url(asset.png) }")
            | "/asset.png" -> reply "200 OK" [ "Content-Type: image/png" ] [| 1uy; 2uy; 3uy |]
            | "/file.pdf" -> reply "200 OK" [ "Content-Type: application/pdf" ] [| 4uy; 5uy |]
            | _ -> notFound)
    let root = site.Start()
    use http = RequestTransport.CreateClient()
    let options =
        { StartUrl = root + "/index"; MaxDepth = 2; MaxItems = 20; SameSite = true
          Extensions = ".pdf"; OfflineDirectory = Some tmp }
    try
        let! found = SiteCrawler.crawl http options CancellationToken.None
        Assert.Equal(3, found.Items.Length)
        Assert.Equal(2, found.Items |> List.filter _.IsPage |> List.length)
        Assert.Empty outside.Requests
        Assert.Equal(1, site.Requests |> Array.filter (fun request -> request.Target = "/file.pdf") |> Array.length)
        let index = File.ReadAllText found.OfflineIndex.Value
        Assert.DoesNotContain("src=\"asset.png\"", index)
        Assert.Equal(5, Directory.GetFiles(tmp).Length)
        let image = Assert.Single(Directory.GetFiles(tmp, "*.png"))
        Assert.Equal<byte>([| 1uy; 2uy; 3uy |], File.ReadAllBytes image)
        let! bounded = SiteCrawler.crawl http { options with MaxItems = 2; OfflineDirectory = None } CancellationToken.None
        Assert.True bounded.LimitReached
        Assert.True(bounded.Items.Length <= 2)
        let! shallow = SiteCrawler.crawl http { options with MaxDepth = 0; OfflineDirectory = None } CancellationToken.None
        Assert.Single(shallow.Items) |> ignore
    finally
        if Directory.Exists tmp then Directory.Delete(tmp, true)
}

[<Fact>]
let ``crawler cancellation stops an outstanding page response`` () = task {
    use sending = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    use site =
        new LoopbackServer(
            (fun _ -> reply "200 OK" [ "Content-Type: text/html" ] (Encoding.UTF8.GetBytes "<html>slow</html>")),
            writeBody = (fun _ _ _ -> sending.Set(); release.Wait(TimeSpan.FromSeconds 5.) |> ignore))
    use http = RequestTransport.CreateClient()
    use cts = new CancellationTokenSource()
    let work =
        SiteCrawler.crawl http
            { StartUrl = site.Start(); MaxDepth = 1; MaxItems = 10; SameSite = true; Extensions = ""; OfflineDirectory = None } cts.Token
    try
        Assert.True(sending.Wait(TimeSpan.FromSeconds 5.))
        cts.Cancel()
        let! _ = Assert.ThrowsAnyAsync<OperationCanceledException>(fun () -> work :> Task)
        ()
    finally release.Set()
}

[<Fact>]
let ``server names use categories and collision reservation while explicit paths survive restart`` () =
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    let db = Path.Combine(tmp, "ray.db")
    let automatic = Path.Combine(tmp, "classified")
    let once = Path.Combine(tmp, "explicit")
    let settings = { EngineSettings.defaults with SaveDirectory = Path.Combine(tmp, "default") }
    let payload = Array.create 1024 0x52uy
    use server = new LoopbackServer(rangeResponse payload)
    let origin = server.Start()
    try
        let explicitId =
            use http = RequestTransport.CreateClient()
            use store = new TaskStore(db)
            use manager = new DownloadManager(settings, store, http)
            manager.SaveCategories [ { Name = "二进制"; Extensions = ".bin"; Directory = automatic } ]
            manager.Add(origin + "/first", "", addOnly = true) |> ignore
            manager.Add(origin + "/second", "", addOnly = true) |> ignore
            (manager.Add(origin + "/third", once, fileName = "chosen.bin", addOnly = true)).Id
        use http = RequestTransport.CreateClient()
        use store = new TaskStore(db)
        use manager = new DownloadManager(settings, store, http)
        manager.Register(Http, HttpDownload.start)
        manager.LoadPersisted()
        for info in manager.Snapshot() do manager.Resume info.Id
        Assert.True(SpinWait.SpinUntil((fun () -> manager.Snapshot() |> List.forall (fun info -> info.State = Completed)), 5000))
        let tasks = manager.Snapshot()
        Assert.Equal(3, tasks |> List.map (fun info -> info.SavePath) |> List.distinct |> List.length)
        for info in tasks do
            if info.Id = explicitId then
                Assert.Equal(Path.Combine(once, "chosen.bin"), info.SavePath)
            else
                Assert.Equal(automatic, Path.GetDirectoryName info.SavePath)
                Assert.Equal(Some "二进制", manager.CategoryOf info.Id)
            Assert.Equal<byte>(payload, File.ReadAllBytes info.SavePath)
    finally
        use connection = new SqliteConnection($"Data Source={db}")
        SqliteConnection.ClearPool connection
        if Directory.Exists tmp then Directory.Delete(tmp, true)

[<Theory>]
[<InlineData("changed")>]
[<InlineData("unchanged")>]
[<InlineData("missing")>]
[<InlineData("truncated")>]
[<InlineData("legacy")>]
[<InlineData("last-modified")>]
[<InlineData("refresh-same")>]
[<InlineData("refresh-changed")>]
let ``resume after same length source changes never completes a mixed file`` (scenario: string) =
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    let db = Path.Combine(tmp, "ray.db")
    let refresh = scenario.StartsWith("refresh-")
    let changed = List.contains scenario ["changed"; "last-modified"; "refresh-changed"]
    let first = Array.create 128_000 0x41uy
    let second = Array.create 128_000 0x42uy
    let mutable version = 0
    use blocked = new ManualResetEventSlim(false)
    use release = new ManualResetEventSlim(false)
    use server =
        new LoopbackServer(fun request ->
            let current = Volatile.Read(&version)
            if current = 0 && request.Headers.TryFind "range" = Some "bytes=64000-127999" then
                blocked.Set()
                release.Wait(TimeSpan.FromSeconds 10.) |> ignore
            let payload, etag = if current = 0 then first, "\"A\"" else second, "\"B\""
            let expectedValidator =
                if scenario = "last-modified" then
                    if current = 0 then "Tue, 01 Dec 2026 12:00:00 GMT" else "Wed, 02 Dec 2026 11:00:00 GMT"
                else etag
            let response =
                match request.Headers.TryFind "if-range" with
                | Some value when value <> expectedValidator -> ok payload
                | _ -> rangeResponse payload request
            let validator =
                if scenario = "last-modified" then
                    [ "Date: Wed, 02 Dec 2026 12:00:00 GMT"
                      (if current = 0 then "Last-Modified: Tue, 01 Dec 2026 12:00:00 GMT"
                       else "Last-Modified: Wed, 02 Dec 2026 11:00:00 GMT") ]
                else [ $"ETag: {etag}" ]
            { response with Headers = validator @ (response.Headers |> List.filter (fun h -> not (h.StartsWith "ETag:"))) })
    let origin = server.Start()
    let settings =
        { EngineSettings.defaults with
            SaveDirectory = tmp
            ConnectionsPerTask = 1
            ChunkSizeBytes = 64_000
            MaxRetries = 0 }
    try
        let id, savedPath =
            use http = RequestTransport.CreateClient()
            use store = new TaskStore(db)
            use manager = new DownloadManager(settings, store, http)
            manager.Register(Http, HttpDownload.start)
            let added = manager.Add(origin + "/version.bin", tmp)
            Assert.True(blocked.Wait(TimeSpan.FromSeconds 5.), "first block must be committed before pausing")
            manager.Pause added.Id
            Assert.True(SpinWait.SpinUntil((fun () ->
                manager.Snapshot() |> List.exists (fun info -> info.Id = added.Id && info.State = Paused)), 5000))
            release.Set()
            if refresh then
                let replacement = origin + "/refreshed?signature=test-only"
                let renewed = { RequestContext.empty with UserAgent = "Ray-Renewed-Fixture" }
                manager.UpdateSource(added.Id, replacement, requestContext = renewed)
                Assert.Equal(replacement, (Assert.Single(store.LoadAll())).Url)
                if OperatingSystem.IsWindows() then
                    use audit = new SqliteConnection($"Data Source={db};Pooling=False")
                    audit.Open()
                    use cmd = audit.CreateCommand()
                    cmd.CommandText <- "SELECT url FROM tasks JOIN request_options ON tasks.id=task_id WHERE protected_source IS NOT NULL"
                    Assert.Equal(origin + "/refreshed", cmd.ExecuteScalar() :?> string)
            if scenario = "legacy" then store.SaveHttpSource(added.Id, None)
            added.Id, (manager.Snapshot() |> List.find (fun info -> info.Id = added.Id)).SavePath
        if changed then Volatile.Write(&version, 1)
        if scenario = "missing" then File.Delete savedPath
        if scenario = "truncated" then
            use file = File.OpenWrite savedPath
            file.SetLength 1234L
        use resumedHttp = RequestTransport.CreateClient()
        use resumedStore = new TaskStore(db)
        use resumedManager = new DownloadManager(settings, resumedStore, resumedHttp)
        resumedManager.Register(Http, HttpDownload.start)
        resumedManager.LoadPersisted()
        resumedManager.Resume id
        let current () = resumedManager.Snapshot() |> List.find (fun info -> info.Id = id)
        Assert.True(SpinWait.SpinUntil((fun () -> List.contains (current ()).State [ Completed; Failed ]), 5000))
        let completed = current ()
        Assert.True(completed.State = Completed, defaultArg completed.Error "not completed")
        Assert.Equal(savedPath, completed.SavePath)
        if refresh then Assert.Contains(server.Requests, fun request -> request.Target = "/refreshed?signature=test-only" && request.Headers.TryFind "user-agent" = Some "Ray-Renewed-Fixture")
        let actual = File.ReadAllBytes completed.SavePath
        Assert.True(actual = first || actual = second,
                    $"Completed file mixes source versions: first={actual[0]}, second={actual[64000]}")
        Assert.Equal(128_000L, completed.Progress.Downloaded)
        if changed then Assert.Equal<byte>(second, actual)
        else Assert.Equal<byte>(first, actual)
        if scenario = "unchanged" || scenario = "refresh-same" then
            Assert.Equal(1, server.Requests |> Array.filter (fun request -> request.Headers.TryFind "range" = Some "bytes=0-63999") |> Array.length)
    finally
        release.Set()
        use connection = new SqliteConnection($"Data Source={db}")
        SqliteConnection.ClearPool connection
        if Directory.Exists tmp then Directory.Delete(tmp, true)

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
    Assert.True(server.Requests.Length >= 5, "probe, redirect and initial ranges must be observed")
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
    Assert.True(server.Requests.Length >= 4, "probe, redirect and initial ranges must be observed")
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

[<Theory>]
[<InlineData(false)>]
[<InlineData(true)>]
let ``HLS sliding window checkpoints resume after restart and reject a changed playlist`` changeSource =
    let root = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    let db = Path.Combine(root, "ray.db")
    let count = 192
    let mutable version = 0
    use release = new ManualResetEventSlim(false)
    let body v index = Array.create 128 (byte ((v + index) % 251))
    let serve request =
        if request.Target = "/vod.m3u8" || request.Target.StartsWith("/renewed.m3u8?") then
            let entries = [ for i in 0 .. count - 1 -> $"#EXTINF:1,\n/{version}/{i}" ]
            ok (Encoding.UTF8.GetBytes(String.concat "\n" (["#EXTM3U"] @ entries @ ["#EXT-X-ENDLIST"])))
        else
            let parts = request.Target.Split('/')
            if parts[2] = "4" then release.Wait(TimeSpan.FromSeconds 10.) |> ignore
            ok (body (int parts[1]) (int parts[2]))
    use server = new LoopbackServer(serve)
    let url = server.Start() + "/vod.m3u8"
    let settings = { EngineSettings.defaults with SaveDirectory = root; ConnectionsPerTask = 4 }
    try
        let id =
            use client = RequestTransport.CreateClient()
            use store = new TaskStore(db)
            use manager = new DownloadManager(settings, store, client)
            manager.Register(Hls, HlsDownload.start)
            let info = manager.Add(url, root)
            Assert.True(SpinWait.SpinUntil((fun () -> server.Requests |> Array.exists (fun r -> r.Target = "/0/7")), 5000))
            Thread.Sleep 100
            Assert.Equal(9, server.Requests.Length) // playlist, four committed and four in the window
            let partial = Assert.Single(manager.Snapshot())
            Assert.Equal(512L, partial.Progress.Downloaded)
            Assert.Equal(Some(int64 count * 128L), partial.Progress.Total)
            manager.Pause info.Id
            Assert.True(SpinWait.SpinUntil((fun () -> (Assert.Single(manager.Snapshot())).State = Paused), 5000))
            manager.UpdateSource(info.Id, url.Replace("vod.m3u8", "renewed.m3u8?signature=renewed"))
            info.Id
        if changeSource then version <- 1
        release.Set()
        let before = server.Requests.Length
        use client = RequestTransport.CreateClient()
        use store = new TaskStore(db)
        use manager = new DownloadManager(settings, store, client)
        manager.Register(Hls, HlsDownload.start)
        manager.LoadPersisted()
        manager.Resume id
        Assert.True(SpinWait.SpinUntil((fun () -> (Assert.Single(manager.Snapshot())).State = Completed), 10000))
        let info = Assert.Single(manager.Snapshot())
        let bytes = [| 0 .. count - 1 |] |> Array.collect (body version)
        Assert.Equal<byte>(bytes, File.ReadAllBytes info.SavePath)
        Assert.Equal(int64 bytes.Length, info.Progress.Downloaded)
        Assert.Equal(Some(int64 bytes.Length), info.Progress.Total)
        Assert.Equal((if changeSource then count + 1 else count - 3), server.Requests.Length - before)
    finally
        release.Set()
        use connection = new SqliteConnection($"Data Source={db}")
        SqliteConnection.ClearPool connection
        if Directory.Exists root then Directory.Delete(root, true)
