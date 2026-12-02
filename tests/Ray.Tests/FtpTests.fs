module Ray.Tests.FtpTests

open System
open System.Collections.Concurrent
open System.IO
open System.Net
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Xunit
open Ray.Core
open Ray.Engine
open Ray.Ftp

type private FtpFixture(allowRest: bool) =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    let cancellation = new CancellationTokenSource()
    let clients = ConcurrentBag<TcpClient>()
    let rests = ConcurrentQueue<int64>()
    let mutable version = 0
    let mutable slow = true
    let payload () = Array.init 128_000 (fun index -> byte ((index + Volatile.Read(&version)) % 251))
    do listener.Start()
    let handle (client: TcpClient) =
        use client = client
        use stream = client.GetStream()
        use reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true)
        use writer = new StreamWriter(stream, Encoding.ASCII, 1024, true, AutoFlush = true, NewLine = "\r\n")
        let send text = writer.WriteLine(text: string)
        let mutable passive: TcpListener option = None
        let mutable offset = 0L
        let mutable username = ""
        let mutable authenticated = false
        let mutable binary = false
        try
            send "220 Ray FTP fixture"
            let mutable reading = true
            while reading && not cancellation.IsCancellationRequested do
                let line = reader.ReadLine()
                if isNull line then reading <- false
                else
                    let command = line.Split(' ', 2)
                    let argument = if command.Length = 2 then command[1] else ""
                    match command[0].ToUpperInvariant() with
                    | "USER" -> username <- argument; send "331 Password required"
                    | "PASS" ->
                        authenticated <- username = "anonymous" || (username = "fixture" && argument = "fixture-secret")
                        send (if authenticated then "230 Logged in" else "530 Not logged in")
                    | "QUIT" -> send "221 Goodbye"; reading <- false
                    | _ when not authenticated -> send "530 Not logged in"
                    | "TYPE" -> binary <- argument = "I"; send "200 OK"
                    | "OPTS" | "NOOP" -> send "200 OK"
                    | "PWD" -> send "257 \"/\""
                    | "CWD" -> send "250 Directory changed"
                    | "SIZE" -> send (if binary then "213 128000" else "550 SIZE not allowed in ASCII mode")
                    | "MDTM" -> send (if version = 0 then "213 20261202120000" else "213 20261202120001")
                    | "PASV" | "EPSV" as mode ->
                        passive |> Option.iter _.Stop()
                        let data = new TcpListener(IPAddress.Loopback, 0)
                        data.Start()
                        passive <- Some data
                        let port = (data.LocalEndpoint :?> IPEndPoint).Port
                        send (if mode = "PASV" then $"227 Entering Passive Mode (127,0,0,1,{port / 256},{port % 256})"
                              else $"229 Entering Extended Passive Mode (|||{port}|)")
                    | "REST" ->
                        if allowRest then
                            offset <- Int64.Parse argument
                            rests.Enqueue offset
                            send "350 Restart accepted"
                        else send "502 REST unsupported"
                    | "RETR" ->
                        send "150 Opening binary data connection"
                        use data = passive.Value.AcceptTcpClientAsync(cancellation.Token).AsTask().GetAwaiter().GetResult()
                        use output = data.GetStream()
                        let bytes = payload ()
                        try
                            let mutable position = int offset
                            while position < bytes.Length do
                                let count = min 1024 (bytes.Length - position)
                                output.Write(bytes, position, count)
                                position <- position + count
                                if slow then Thread.Sleep 4
                        with :? IOException -> ()
                        data.Close()
                        offset <- 0L
                        send "226 Transfer complete"
                    | _ -> send "502 Unsupported"
        with _ -> ()
        passive |> Option.iter _.Stop()
    let worker = task {
        while not cancellation.IsCancellationRequested do
            try
                let! client = listener.AcceptTcpClientAsync cancellation.Token
                clients.Add client
                Task.Run(fun () -> handle client) |> ignore
            with :? OperationCanceledException -> ()
    }
    member _.Url = $"ftp://127.0.0.1:{(listener.LocalEndpoint :?> IPEndPoint).Port}/file.bin"
    member _.Payload = payload ()
    member _.Rests = rests.ToArray()
    member _.ChangeVersion() = Interlocked.Exchange(&version, 1) |> ignore
    member _.Fast() = slow <- false
    interface IDisposable with
        member _.Dispose() =
            cancellation.Cancel()
            listener.Stop()
            for client in clients do client.Dispose()
            worker.GetAwaiter().GetResult()
            cancellation.Dispose()

[<Theory>]
[<InlineData("resume")>]
[<InlineData("no-rest")>]
[<InlineData("refresh")>]
[<InlineData("changed")>]
[<InlineData("missing")>]
let ``ftp authenticated transfer resumes or safely redownloads across restart`` scenario =
    let directory = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    let db = Path.Combine(directory, "ray.db")
    let settings = { EngineSettings.defaults with SaveDirectory = directory; MaxRetries = 0 }
    use server = new FtpFixture(scenario <> "no-rest")
    try
        let id, path =
            use http = new Http.HttpClient()
            use store = new TaskStore(db)
            use manager = new DownloadManager(settings, store, http)
            manager.Register(Ftp, FtpDownload.start)
            let url = server.Url.Replace("ftp://", "ftp://fixture:fixture-secret@")
            let added = manager.Add(url, "")
            Assert.DoesNotContain("fixture-secret", added.Url)
            let current () = Assert.Single(manager.Snapshot())
            Assert.True(SpinWait.SpinUntil((fun () -> (current ()).Progress.Downloaded >= 8192L || (current ()).State = Failed), 5000))
            Assert.True((current ()).State <> Failed, defaultArg (current ()).Error "transfer failed")
            manager.Pause added.Id
            Assert.True(SpinWait.SpinUntil((fun () -> (current ()).State = Paused), 5000))
            if scenario = "refresh" then manager.UpdateSource(added.Id, server.Url.Replace("file.bin", "renewed.bin"))
            added.Id, (current ()).SavePath
        if scenario = "changed" then server.ChangeVersion()
        if scenario = "missing" then File.Delete path
        server.Fast()
        use http = new Http.HttpClient()
        use store = new TaskStore(db)
        use manager = new DownloadManager(settings, store, http)
        manager.Register(Ftp, FtpDownload.start)
        manager.LoadPersisted()
        manager.Resume id
        let current () = Assert.Single(manager.Snapshot())
        Assert.True(SpinWait.SpinUntil((fun () -> [ Completed; Failed ] |> List.contains (current ()).State), 5000))
        Assert.True((current ()).State = Completed, defaultArg (current ()).Error "not complete")
        Assert.Equal<byte>(server.Payload, File.ReadAllBytes (current ()).SavePath)
        Assert.Equal(128_000L, (current ()).Progress.Downloaded)
        Assert.Equal(path, (current ()).SavePath)
        if scenario = "resume" || scenario = "refresh" then Assert.Contains(server.Rests, fun offset -> offset > 0L)
    finally
        use connection = new SqliteConnection($"Data Source={db}")
        SqliteConnection.ClearPool connection
        if Directory.Exists directory then Directory.Delete(directory, true)

[<Theory>]
[<InlineData(true)>]
[<InlineData(false)>]
let ``ftp anonymous login and authentication failure are visible`` anonymous =
    use server = new FtpFixture(true)
    server.Fast()
    let directory = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    use http = new Http.HttpClient()
    use store = new TaskStore(Path.Combine(directory, "ray.db"))
    use manager = new DownloadManager({ EngineSettings.defaults with SaveDirectory = directory; MaxRetries = 0 }, store, http)
    manager.Register(Ftp, FtpDownload.start)
    let context = if anonymous then RequestContext.empty else { RequestContext.empty with Username = "wrong"; Password = "wrong" }
    manager.Add(server.Url, "", requestContext = context) |> ignore
    let current () = Assert.Single(manager.Snapshot())
    Assert.True(SpinWait.SpinUntil((fun () -> [ Completed; Failed ] |> List.contains (current ()).State), 5000))
    if anonymous then
        Assert.True((current ()).State = Completed, defaultArg (current ()).Error "not complete")
        Assert.Equal<byte>(server.Payload, File.ReadAllBytes (current ()).SavePath)
    else
        Assert.Equal(Failed, (current ()).State)
        Assert.Contains("FTP 登录失败", (current ()).Error.Value)

[<Fact>]
let ``ftp keeps case sensitive paths distinct and rejects ignored proxy configuration`` () =
    let directory = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    use http = new Http.HttpClient()
    use store = new TaskStore(Path.Combine(directory, "ray.db"))
    use manager = new DownloadManager({ EngineSettings.defaults with SaveDirectory = directory }, store, http)
    manager.Add("ftp://example.test/file.bin", "", addOnly = true) |> ignore
    manager.Add("ftp://example.test/File.bin", "", addOnly = true) |> ignore
    Assert.Equal(2, manager.Snapshot().Length)
    let proxy = { RequestContext.empty with ProxyUrl = "http://127.0.0.1:8888" }
    Assert.Throws<ArgumentException>(fun () ->
        manager.Add("ftp://example.test/proxy.bin", "", requestContext = proxy, addOnly = true) |> ignore) |> ignore
