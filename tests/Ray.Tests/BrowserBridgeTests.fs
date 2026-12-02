module Ray.Tests.BrowserBridgeTests

open System
open System.IO
open System.Net.Http
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Xunit
open Ray.Browser
open Ray.Core
open Ray.Engine

let private origin = Bridge.extensionOrigin "abcdefghijklmnopabcdefghijklmnop"

let private submission =
    { Version = 1
      Action = "add"
      Url = "https://download.example/file?ticket=private-test-ticket"
      FileName = "../browser-name.bin"
      Protocol = "http"
      Cookie = "session=private-test-cookie"
      Referer = "https://download.example/page"
      UserAgent = "Ray integration test"
      Authorization = "Bearer private-test-token" }

[<Fact>]
let ``desktop browser inbox applies classification to suggested filename`` () = task {
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    let target = Path.Combine(tmp, "documents")
    use http = new HttpClient()
    use store = new TaskStore(Path.Combine(tmp, "ray.db"))
    use manager = new DownloadManager({ EngineSettings.defaults with SaveDirectory = tmp }, store, http)
    manager.SaveCategories [ { Name = "文档"; Extensions = ".pdf"; Directory = target } ]
    manager.Register(Http, fun ctx -> Task.Delay(Timeout.InfiniteTimeSpan, ctx.Ct))
    Bridge.configure tmp [| "abcdefghijklmnopabcdefghijklmnop" |]
    let _, key = Bridge.readConfiguration tmp |> Option.get
    use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.)
    let server = Ray.App.BrowserInbox.start tmp manager http timeout.Token
    try
        let! result = Bridge.send (Bridge.pipeName tmp) key origin { submission with FileName = "browser.pdf" } timeout.Token
        Assert.True(result.Ok, result.Error)
        let task = Assert.Single(manager.Snapshot())
        Assert.Equal(target, Path.GetDirectoryName task.SavePath)
        Assert.Equal(Some "文档", manager.CategoryOf task.Id)
    finally
        timeout.Cancel()
        server.GetAwaiter().GetResult()
}

[<Fact>]
let ``pipe rejects a bad key origin and protocol version before dispatch`` () =
    task {
        let pipeName = "Ray.Tests." + Guid.NewGuid().ToString("N")
        let key = RandomNumberGenerator.GetBytes 32
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)
        let mutable submissions = 0
        let server =
            Bridge.listen pipeName (fun () -> Some([| origin |], key)) (fun _ _ ->
                Interlocked.Increment(&submissions) |> ignore
                Task.FromResult Bridge.accepted) timeout.Token

        try
            let! invalidKey = Bridge.send pipeName (RandomNumberGenerator.GetBytes 32) origin submission timeout.Token
            let! invalidOrigin = Bridge.send pipeName key (Bridge.extensionOrigin "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa") submission timeout.Token
            let! invalidVersion = Bridge.send pipeName key origin { submission with Version = 2 } timeout.Token
            Assert.False invalidKey.Ok
            Assert.False invalidOrigin.Ok
            Assert.False invalidVersion.Ok
            Assert.Equal(0, Volatile.Read(&submissions))

            let! valid = Bridge.send pipeName key origin submission timeout.Token
            Assert.True valid.Ok
            Assert.Equal(1, Volatile.Read(&submissions))
        finally
            timeout.Cancel()
            server.GetAwaiter().GetResult()
    }

[<Fact>]
let ``a slow playlist inspection leaves the bridge available for downloads`` () =
    task {
        let name = "Ray.Tests." + Guid.NewGuid().ToString("N")
        let key = RandomNumberGenerator.GetBytes 32
        let inspecting = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        let release = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
        use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)
        let server =
            Bridge.listen name (fun () -> Some([| origin |], key)) (fun request ct ->
                task {
                    if request.Action = "inspectHls" then
                        inspecting.TrySetResult() |> ignore
                        do! release.Task.WaitAsync ct
                    return Bridge.accepted
                }) timeout.Token

        try
            let pending = Bridge.send name key origin { submission with Action = "inspectHls" } timeout.Token
            do! inspecting.Task.WaitAsync timeout.Token
            let! download = Bridge.send name key origin submission timeout.Token
            Assert.True(download.Ok, download.Error)
            Assert.False pending.IsCompleted
            release.TrySetResult() |> ignore
            let! inspected = pending
            Assert.True(inspected.Ok, inspected.Error)
        finally
            timeout.Cancel()
            server.GetAwaiter().GetResult()
    }

[<Fact>]
let ``browser protocol rejects non web sources URL credentials and header injection`` () =
    for source in [ "file:///C:/Windows/win.ini"; "magnet:?xt=urn:btih:xxx"; "https://user:pass@example.test/file" ] do
        match Bridge.parseSource { submission with Url = source } with
        | Error _ -> ()
        | Ok _ -> failwith "An invalid source was accepted"
    match Bridge.parseSource { submission with Cookie = "a=b\r\nAuthorization: Bearer injected" } with
    | Error _ -> ()
    | Ok _ -> failwith "A header containing a line break was accepted"

[<Fact>]
let ``authenticated submission persists Windows protected credentials and signed source`` () =
    task {
        if OperatingSystem.IsWindows() then
            let directory = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
            Directory.CreateDirectory directory |> ignore
            let database = Path.Combine(directory, "ray.db")
            let pipeName = Bridge.pipeName directory
            Bridge.configure directory [| "abcdefghijklmnopabcdefghijklmnop" |]
            let config = Bridge.readConfiguration directory
            let _, key = Option.get config

            try
                use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 10.0)
                use http = new HttpClient()
                use store = new TaskStore(database)
                use manager = new DownloadManager({ EngineSettings.defaults with SaveDirectory = directory }, store, http)

                let server =
                    Bridge.listen pipeName (fun () -> config) (fun message _ ->
                        match Bridge.parseSource message with
                        | Error error -> Task.FromResult(Bridge.failure error)
                        | Ok(url, protocol, fileName, context) ->
                            manager.Add(url, directory, addOnly = true, protocol = protocol, ?fileName = fileName, requestContext = context)
                            |> ignore
                            Task.FromResult Bridge.accepted) timeout.Token

                try
                    let! response = Bridge.send pipeName key origin submission timeout.Token
                    Assert.True(response.Ok, response.Error)
                    let item = Assert.Single(store.LoadAll())
                    Assert.Equal(submission.Url, item.Url)
                    Assert.Equal("browser-name.bin", item.FileName)
                    let context, name = store.LoadRequestOptions item.Id
                    Assert.Equal(submission.Authorization, context.Authorization)
                    Assert.Equal(submission.Cookie, context.Cookie)
                    Assert.Equal(submission.Referer, context.Referer)
                    Assert.Equal(submission.UserAgent, context.UserAgent)
                    Assert.Equal(Some "browser-name.bin", name)
                    store.Upsert { item with State = Paused }

                    use raw = new SqliteConnection($"Data Source={database}")
                    raw.Open()
                    use command = raw.CreateCommand()
                    command.CommandText <- "SELECT url, protected_context, protected_source FROM tasks JOIN request_options ON task_id=id"
                    use reader = command.ExecuteReader()
                    Assert.True(reader.Read())
                    Assert.Equal("https://download.example/file", reader.GetString 0)
                    let encrypted = reader.GetFieldValue<byte array> 1 |> Text.Encoding.UTF8.GetString
                    Assert.DoesNotContain("private-test", encrypted)
                    let source = reader.GetFieldValue<byte array> 2 |> Text.Encoding.UTF8.GetString
                    Assert.DoesNotContain("private-test", source)

                    use reopened = new TaskStore(database)
                    Assert.Equal(submission.Url, (Assert.Single(reopened.LoadAll())).Url)
                    let restored, _ = reopened.LoadRequestOptions item.Id
                    Assert.Equal(context, restored)
                finally
                    timeout.Cancel()
                    server.GetAwaiter().GetResult()
            finally
                SqliteConnection.ClearAllPools()
                Directory.Delete(directory, true)
    }
