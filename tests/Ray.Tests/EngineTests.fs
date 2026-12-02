module Ray.Tests.EngineTests

open System
open System.Collections.Concurrent
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Xunit
open Ray.Core
open Ray.Engine

let private tempWorkspace () =
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory tmp |> ignore
    let destDir = Path.Combine(tmp, "dl")
    Directory.CreateDirectory destDir |> ignore
    tmp, destDir

let private hangingHandler (started: ManualResetEventSlim) =
    fun (ctx: SessionContext) ->
        task {
            try
                started.Set()
                do! Task.Delay(Timeout.InfiniteTimeSpan).WaitAsync(ctx.Ct)
            with :? OperationCanceledException -> ()
        }
        :> Task

[<Fact>]
let ``expected checksum survives restart and fails on mismatching file`` () =
    let tmp, destDir = tempWorkspace ()
    let db = Path.Combine(tmp, "ray.db")
    let settings = { EngineSettings.defaults with SaveDirectory = destDir }
    let id =
        use http = new HttpClient()
        use store = new TaskStore(db)
        use manager = new DownloadManager(settings, store, http)
        let info = manager.Add("https://example.test/hash.bin", destDir, addOnly = true,
                               expectedSha256 = String.replicate 64 "0")
        info.Id
    use resumedHttp = new HttpClient()
    use resumedStore = new TaskStore(db)
    use resumed = new DownloadManager(settings, resumedStore, resumedHttp)
    resumed.Register(Http, fun session -> task { File.WriteAllText(session.Info.SavePath, "abc") })
    resumed.LoadPersisted()
    resumed.Resume id
    let current () = Assert.Single(resumed.Snapshot())
    Assert.True(SpinWait.SpinUntil((fun () -> (current ()).State = Failed), 5000))
    Assert.Contains("SHA-256 校验失败", (current ()).Error.Value)

[<Fact>]
let ``remove while waiting for magnet metadata drops the task and does not resurrect`` () =
    let tmp, destDir = tempWorkspace ()
    use http = new HttpClient()
    use store = new TaskStore(Path.Combine(tmp, "ray.db"))
    use manager =
        new DownloadManager({ EngineSettings.defaults with SaveDirectory = destDir }, store, http)

    let started = new ManualResetEventSlim(false)
    let finished = new ManualResetEventSlim(false)

    manager.Register(
        Torrent,
        fun ctx ->
            task {
                try
                    ctx.Sink.SetFileName "正在获取磁力元数据…"
                    started.Set()
                    do! Task.Delay(Timeout.InfiniteTimeSpan).WaitAsync(ctx.Ct)
                finally
                    finished.Set()
            }
            :> Task
    )

    let events = ResizeArray<EngineEvent>()
    use _sub = manager.Events.Subscribe events.Add

    let info =
        manager.Add("magnet:?xt=urn:btih:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", destDir)

    Assert.True(started.Wait(TimeSpan.FromSeconds 5.0), "handler did not start")

    manager.Remove(info.Id, false)

    Assert.Empty(manager.Snapshot())
    Assert.Empty(store.LoadAll())
    Assert.Contains(events, fun e -> e = TaskRemoved info.Id)

    Assert.True(finished.Wait(TimeSpan.FromSeconds 5.0), "handler did not observe cancel")
    Assert.Empty(store.LoadAll())
    Assert.Empty(manager.Snapshot())

[<Fact>]
let ``duplicate in-progress url is rejected`` () =
    let tmp, destDir = tempWorkspace ()
    use http = new HttpClient()
    use store = new TaskStore(Path.Combine(tmp, "ray.db"))
    use manager =
        new DownloadManager({ EngineSettings.defaults with SaveDirectory = destDir }, store, http)

    let started = new ManualResetEventSlim(false)
    manager.Register(Http, hangingHandler started)

    let info = manager.Add("https://example.test/file.bin", destDir)
    Assert.True(started.Wait(TimeSpan.FromSeconds 5.0))

    let ex =
        Assert.Throws<InvalidOperationException>(fun () ->
            manager.Add("https://example.test/file.bin", destDir) |> ignore)

    Assert.Contains("已在列表中", ex.Message)
    manager.Remove(info.Id, false)

[<Fact>]
let ``max concurrent queues extra tasks and starts them later`` () =
    let tmp, destDir = tempWorkspace ()
    use http = new HttpClient()
    use store = new TaskStore(Path.Combine(tmp, "ray.db"))

    use manager =
        new DownloadManager(
            { EngineSettings.defaults with
                SaveDirectory = destDir
                MaxConcurrentTasks = 1 },
            store,
            http
        )

    let started = new ManualResetEventSlim(false)
    manager.Register(Http, hangingHandler started)

    let first = manager.Add("https://example.test/a.bin", destDir)
    Assert.True(started.Wait(TimeSpan.FromSeconds 5.0))
    let second = manager.Add("https://example.test/b.bin", destDir)

    Assert.Equal(Running, first.State)
    Assert.Equal(Queued, second.State)

    let secondStarted = new ManualResetEventSlim(false)
    use _sub =
        manager.Events.Subscribe(fun evt ->
            match evt with
            | TaskUpdated info when info.Id = second.Id && info.State = Running ->
                secondStarted.Set()
            | _ -> ())

    manager.Pause first.Id
    Assert.True(secondStarted.Wait(TimeSpan.FromSeconds 5.0), "queued task did not start")

type private ManualClock(start: DateTimeOffset) =
    inherit TimeProvider()

    let mutable now = start
    let mutable timer = None

    override _.GetUtcNow() = now

    override _.CreateTimer(callback, state, dueTime, period) =
        timer <- Some(now + dueTime, period, callback, state)
        { new ITimer with
            member _.Change(next, interval) =
                timer <- Some(now + next, interval, callback, state)
                true

            member _.Dispose() = timer <- None

            member _.DisposeAsync() =
                timer <- None
                ValueTask() }

    member _.Advance(elapsed: TimeSpan) =
        now <- now + elapsed
        match timer with
        | Some(due, interval, callback, state) when now >= due ->
            timer <- Some(now + interval, interval, callback, state)
            callback.Invoke state
        | _ -> ()

let private status (manager: DownloadManager) id =
    manager.Snapshot() |> List.find (fun info -> info.Id = id) |> _.State

let private waitForState manager id state =
    Assert.True(
        SpinWait.SpinUntil((fun () -> status manager id = state), TimeSpan.FromSeconds 5.),
        $"Task never entered {state}. Current state: {status manager id}"
    )

let private noWorkUntilCanceled (ctx: SessionContext) =
    Task.Delay(Timeout.InfiniteTimeSpan, ctx.Ct)

[<Theory>]
[<InlineData("clean", "passed")>]
[<InlineData("threat", "threat")>]
[<InlineData("error", "failed")>]
let ``post download scanner preserves literal paths and persists distinct results`` mode expected =
    let tmp, destDir = tempWorkspace ()
    let db = Path.Combine(tmp, "ray.db")
    let audit = Path.Combine(tmp, "scanner-argument.txt")
    let script = Path.GetFullPath(Path.Combine(__SOURCE_DIRECTORY__, "..", "..", "scripts", "mock-scanner.ps1"))
    let executable = Path.Combine(Environment.GetFolderPath Environment.SpecialFolder.System, "WindowsPowerShell", "v1.0", "powershell.exe")
    let settings = { EngineSettings.defaults with SaveDirectory = destDir }
    let id =
        use http = new HttpClient()
        use store = new TaskStore(db)
        use manager = new DownloadManager(settings, store, http)
        manager.ConfigureScanner
            { FileScanner.defaults with Enabled = true; Executable = executable
                                        Arguments = [| "-NoProfile"; "-NonInteractive"; "-File"; script; "{file}"; mode; audit |] }
        (manager.Add("https://example.test/scan", "", fileName = "scan [a]& 中文.bin", addOnly = true)).Id
    do
        use http = new HttpClient()
        use store = new TaskStore(db)
        use manager = new DownloadManager(settings, store, http)
        manager.Register(Http, fun ctx -> task {
            File.WriteAllText(ctx.Info.SavePath, "scanner fixture")
            ctx.Sink.SetTotal 15L
            ctx.Sink.AddBytes 15L
        })
        manager.LoadPersisted()
        manager.Resume id
        let current () = Assert.Single(manager.Snapshot())
        Assert.True(SpinWait.SpinUntil((fun () -> [ Completed; Failed ] |> List.contains (current ()).State), 15000))
        Assert.Equal(Some expected, manager.ScanOf id |> Option.map _.Status)
        Assert.Equal((current ()).SavePath, File.ReadAllText audit)
        Assert.Equal((if mode = "clean" then Completed else Failed), (current ()).State)
    use http = new HttpClient()
    use store = new TaskStore(db)
    use manager = new DownloadManager(settings, store, http)
    manager.LoadPersisted()
    Assert.Equal(Some expected, manager.ScanOf id |> Option.map _.Status)
    Assert.True manager.ScannerSettings.Enabled
    File.Delete audit
    let manual = manager.Rescan(id, CancellationToken.None).GetAwaiter().GetResult()
    Assert.Equal(expected, manual.Status)
    Assert.True(File.Exists audit)

[<Fact>]
let ``quota usage survives restart and new period resumes only quota paused tasks`` () =
    let tmp, destDir = tempWorkspace ()
    let db = Path.Combine(tmp, "ray.db")
    let clock = ManualClock(DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero))
    let settings = { EngineSettings.defaults with SaveDirectory = destDir }
    let manualId, quotaId =
        use http = new HttpClient()
        use store = new TaskStore(db)
        use manager = new DownloadManager(settings, store, http, clock)
        manager.LoadPersisted()
        manager.ConfigureQuota(64L, TimeSpan.FromMinutes 1.)
        manager.Register(Http, fun ctx -> task {
            if ctx.Info.Url.EndsWith "/quota" then
                do! ctx.Limiter.WaitAsync(64, ctx.Ct)
                ctx.Sink.AddBytes 64L
            do! Task.Delay(Timeout.InfiniteTimeSpan, ctx.Ct)
        })
        let manual = manager.Add("https://example.test/manual", "")
        manager.Pause manual.Id
        waitForState manager manual.Id Paused
        let quota = manager.Add("https://example.test/quota", "")
        waitForState manager quota.Id Paused
        Assert.Equal(64L, manager.Quota.UsedBytes)
        Assert.Contains("配额", (manager.Snapshot() |> List.find (fun info -> info.Id = quota.Id)).Error.Value)
        manual.Id, quota.Id
    use http = new HttpClient()
    use store = new TaskStore(db)
    use manager = new DownloadManager(settings, store, http, clock)
    manager.Register(Http, fun ctx -> task {
        do! ctx.Limiter.WaitAsync(3, ctx.Ct)
        File.WriteAllText(ctx.Info.SavePath, "abc")
        ctx.Sink.AddBytes 3L
    })
    manager.LoadPersisted()
    Assert.Equal(64L, manager.Quota.UsedBytes)
    Assert.Equal(Paused, status manager quotaId)
    clock.Advance(TimeSpan.FromMinutes 1.)
    waitForState manager quotaId Completed
    Assert.Equal(Paused, status manager manualId)
    Assert.Equal(3L, manager.Quota.UsedBytes)

[<Fact>]
let ``manual pause overrides a quota hold before renewal`` () =
    let tmp, destDir = tempWorkspace ()
    let clock = ManualClock(DateTimeOffset.UtcNow)
    use http = new HttpClient()
    use store = new TaskStore(Path.Combine(tmp, "ray.db"))
    use manager = new DownloadManager({ EngineSettings.defaults with SaveDirectory = destDir }, store, http, clock)
    manager.LoadPersisted()
    manager.ConfigureQuota(1L, TimeSpan.FromSeconds 1.)
    manager.Register(Http, fun ctx -> task {
        do! ctx.Limiter.WaitAsync(1, ctx.Ct)
        ctx.Sink.AddBytes 1L
    })
    let task = manager.Add("https://example.test/quota", "")
    waitForState manager task.Id Paused
    manager.Pause task.Id
    clock.Advance(TimeSpan.FromSeconds 2.)
    Assert.Equal(Paused, status manager task.Id)

[<Fact>]
let ``classification and directory priority are independent from queue and survive restart`` () =
    let tmp, destDir = tempWorkspace ()
    let db = Path.Combine(tmp, "ray.db")
    let categoryDir = Path.Combine(tmp, "documents")
    let explicitDir = Path.Combine(tmp, "once")
    let settings = { EngineSettings.defaults with SaveDirectory = destDir }
    let ids =
        use http = new HttpClient()
        use store = new TaskStore(db)
        use manager = new DownloadManager(settings, store, http)
        manager.SaveCategories [ { Name = "文件"; Extensions = "pdf,txt"; Directory = categoryDir } ]
        let queue = manager.CreateQueue "稍后"
        let auto = manager.Add("https://example.test/a.PDF", "", addOnly = true, queueId = queue.Id)
        let explicit = manager.Add("https://example.test/b.pdf", explicitDir, addOnly = true)
        let globalDefault = manager.Add("https://example.test/c.bin", "", addOnly = true)
        let selected = manager.Add("https://example.test/d.bin", "", category = "文件", addOnly = true)
        Assert.Equal(categoryDir, Path.GetDirectoryName auto.SavePath)
        Assert.Equal(explicitDir, Path.GetDirectoryName explicit.SavePath)
        Assert.Equal(destDir, Path.GetDirectoryName globalDefault.SavePath)
        Assert.Equal(categoryDir, Path.GetDirectoryName selected.SavePath)
        Assert.Equal(queue.Id, manager.QueueOf auto.Id)
        auto.Id, explicit.Id
    use http = new HttpClient()
    use store = new TaskStore(db)
    use manager = new DownloadManager(settings, store, http)
    manager.LoadPersisted()
    Assert.Equal("文件", (Assert.Single(manager.Categories())).Name)
    Assert.Equal(Some "文件", manager.CategoryOf(fst ids))
    let explicit = manager.Snapshot() |> List.find (fun info -> info.Id = snd ids)
    Assert.Equal(explicitDir, Path.GetDirectoryName explicit.SavePath)

[<Fact>]
let ``named queue order, add-only state and plan survive restart`` () =
    let tmp, destDir = tempWorkspace ()
    let dbPath = Path.Combine(tmp, "ray.db")
    let epoch = DateTimeOffset(2030, 2, 1, 8, 0, 0, TimeSpan.Zero)
    let clock = ManualClock(epoch)
    let plan =
        { StartAt = epoch.AddMinutes 15.
          StopAt = Some(epoch.AddMinutes 20.)
          RepeatEvery = Some(TimeSpan.FromHours 1.)
          RedownloadCompleted = false }
    let settings = { EngineSettings.defaults with MaxConcurrentTasks = 1 }
    use http = new HttpClient()

    let queue, first, second, other, defaultTask =
        use store = new TaskStore(dbPath)
        use manager = new DownloadManager(settings, store, http, clock)
        manager.Register(Http, noWorkUntilCanceled)
        manager.LoadPersisted()
        let queue = manager.CreateQueue "Night"
        let otherQueue = manager.CreateQueue "Weekend"
        let first = manager.Add("https://example.test/a.bin", destDir, queueId = queue.Id)
        let second = manager.Add("https://example.test/b.bin", destDir, queueId = queue.Id, addOnly = true)
        let other = manager.Add("https://example.test/c.bin", destDir, queueId = otherQueue.Id)
        let defaultTask = manager.Add("https://example.test/default.bin", destDir, addOnly = true)
        manager.MoveInQueue(second.Id, -1)
        manager.SetQueuePlan(queue.Id, Some plan)
        queue, first, second, other, defaultTask

    use reopenedStore = new TaskStore(dbPath)
    use reopened = new DownloadManager(settings, reopenedStore, http, clock)
    reopened.Register(Http, noWorkUntilCanceled)
    reopened.LoadPersisted()
    let restored = reopened.Queues() |> List.find (fun item -> item.Id = queue.Id)
    Assert.Equal(Some plan, restored.Plan)
    Assert.False(restored.IsRunning)
    Assert.Equal(3, reopened.Queues().Length)
    let ordered = reopened.QueueTasks(queue.Id) |> List.map _.Id
    Assert.Equal<TaskId list>([ second.Id; first.Id ], ordered)
    Assert.All(reopened.Snapshot(), fun task -> Assert.Equal(Queued, task.State))

    reopened.SetQueueRunning(queue.Id, true)
    Assert.Equal(Running, status reopened second.Id)
    Assert.Equal(Queued, status reopened first.Id)
    Assert.Equal(Queued, status reopened other.Id)
    Assert.Equal(Queued, status reopened defaultTask.Id)
    reopened.SetQueueRunning(queue.Id, false)
    waitForState reopened second.Id Queued

[<Fact>]
let ``periodic timer starts and stops one queue and consumes each edge once`` () =
    let tmp, destDir = tempWorkspace ()
    let epoch = DateTimeOffset(2030, 2, 1, 8, 0, 0, TimeSpan.Zero)
    let clock = ManualClock(epoch)
    use http = new HttpClient()
    use store = new TaskStore(Path.Combine(tmp, "ray.db"))
    use manager = new DownloadManager(EngineSettings.defaults, store, http, clock)
    manager.Register(Http, noWorkUntilCanceled)
    manager.LoadPersisted()
    let queue = manager.CreateQueue "Night"
    let download = manager.Add("https://example.test/a.bin", destDir, queueId = queue.Id, addOnly = true)
    let isRunning () = (manager.Queues() |> List.find (fun item -> item.Id = queue.Id)).IsRunning
    manager.SetQueuePlan(queue.Id,
        Some { StartAt = epoch.AddMinutes 2.
               StopAt = Some(epoch.AddMinutes 4.)
               RepeatEvery = Some(TimeSpan.FromMinutes 10.)
               RedownloadCompleted = false })

    clock.Advance(TimeSpan.FromMinutes 1.)
    Assert.False(isRunning ())
    Assert.Equal(Queued, status manager download.Id)
    clock.Advance(TimeSpan.FromMinutes 1.)
    Assert.True(isRunning ())
    Assert.Equal(Running, status manager download.Id)
    clock.Advance(TimeSpan.FromMinutes 2.)
    Assert.False(isRunning ())
    waitForState manager download.Id Queued
    clock.Advance(TimeSpan.FromMinutes 8.)
    Assert.True(isRunning ())
    Assert.Equal(Running, status manager download.Id)

    manager.SetQueueRunning(queue.Id, false)
    waitForState manager download.Id Queued
    clock.Advance(TimeSpan.FromSeconds 1.)
    Assert.False(isRunning ())
    manager.SetQueuePlan(queue.Id, None)
    clock.Advance(TimeSpan.FromHours 1.)
    Assert.False(isRunning ())

[<Fact>]
let ``missed start is skipped and missed stop prevents work from resuming on reopen`` () =
    let tmp, destDir = tempWorkspace ()
    let dbPath = Path.Combine(tmp, "ray.db")
    let epoch = DateTimeOffset(2030, 2, 1, 8, 0, 0, TimeSpan.Zero)
    let clock = ManualClock(epoch)
    use http = new HttpClient()

    let queue, taskId =
        use store = new TaskStore(dbPath)
        use manager = new DownloadManager(EngineSettings.defaults, store, http, clock)
        manager.Register(Http, noWorkUntilCanceled)
        manager.LoadPersisted()
        let queue = manager.CreateQueue "Planned"
        let download = manager.Add("https://example.test/a.bin", destDir, queueId = queue.Id)
        manager.SetQueuePlan(queue.Id,
            Some { StartAt = epoch.AddMinutes 2.
                   StopAt = Some(epoch.AddMinutes 4.)
                   RepeatEvery = Some(TimeSpan.FromMinutes 10.)
                   RedownloadCompleted = false })
        queue, download.Id

    clock.Advance(TimeSpan.FromMinutes 3.)
    do
        use store = new TaskStore(dbPath)
        use manager = new DownloadManager(EngineSettings.defaults, store, http, clock)
        manager.Register(Http, noWorkUntilCanceled)
        manager.LoadPersisted()
        Assert.Equal(Queued, status manager taskId)
        clock.Advance(TimeSpan.FromSeconds 1.)
        Assert.Equal(Queued, status manager taskId)
        manager.SetQueueRunning(queue.Id, true)
        Assert.Equal(Running, status manager taskId)

    clock.Advance(TimeSpan.FromMinutes 2.)
    use store = new TaskStore(dbPath)
    use reopened = new DownloadManager(EngineSettings.defaults, store, http, clock)
    reopened.Register(Http, noWorkUntilCanceled)
    reopened.LoadPersisted()
    Assert.Equal(Queued, status reopened taskId)
    Assert.False((reopened.Queues() |> List.find (fun item -> item.Id = queue.Id)).IsRunning)
    clock.Advance(TimeSpan.FromMinutes 7.)
    Assert.Equal(Running, status reopened taskId)

[<Fact>]
let ``repeated download resets saved chunks and keeps prior files across restart`` () =
    let tmp, destDir = tempWorkspace ()
    let dbPath = Path.Combine(tmp, "ray.db")
    let epoch = DateTimeOffset(2030, 2, 1, 8, 0, 0, TimeSpan.Zero)
    let clock = ManualClock(epoch)
    let observations = ConcurrentQueue<int * int64 * string option>()
    use http = new HttpClient()

    let handler (ctx: SessionContext) =
        let chunks = ctx.Store.LoadChunks(ctx.Info.Id)
        observations.Enqueue(chunks.Length, ctx.Info.Progress.Downloaded, ctx.FileNameOverride)
        File.WriteAllText(ctx.Info.SavePath, $"copy {observations.Count}")
        ctx.Store.SaveChunks(ctx.Info.Id, Chunks.split 1L 1 |> List.map (fun chunk -> { chunk with Completed = true }))
        ctx.Sink.SetTotal 1L
        Task.CompletedTask

    let orig, queue =
        use store = new TaskStore(dbPath)
        use manager = new DownloadManager(EngineSettings.defaults, store, http, clock)
        manager.Register(Http, handler)
        manager.LoadPersisted()
        let queue = manager.CreateQueue "Periodic"
        manager.SetQueueRunning(queue.Id, true)
        let download = manager.Add("https://example.test/archive.bin", destDir, queueId = queue.Id)
        waitForState manager download.Id Completed
        manager.SetQueuePlan(queue.Id,
            Some { StartAt = epoch.AddMinutes 1.
                   StopAt = None
                   RepeatEvery = Some(TimeSpan.FromMinutes 2.)
                   RedownloadCompleted = true })
        manager.SetQueueRunning(queue.Id, true)
        Assert.Equal(1, observations.Count)
        clock.Advance(TimeSpan.FromMinutes 1.)
        waitForState manager download.Id Completed
        let second = manager.QueueTasks(queue.Id) |> List.exactlyOne
        Assert.Equal("archive (1).bin", second.FileName)
        Assert.Equal("copy 1", File.ReadAllText download.SavePath)
        Assert.Equal("copy 2", File.ReadAllText second.SavePath)
        download, queue

    clock.Advance(TimeSpan.FromMinutes 3.)
    use store = new TaskStore(dbPath)
    use reopened = new DownloadManager(EngineSettings.defaults, store, http, clock)
    reopened.Register(Http, handler)
    reopened.LoadPersisted()
    Assert.Equal(2, observations.Count)
    Assert.Equal(Completed, status reopened orig.Id)
    clock.Advance(TimeSpan.FromMinutes 1.)
    waitForState reopened orig.Id Completed
    let third = reopened.QueueTasks(queue.Id) |> List.exactlyOne
    Assert.Equal(orig.Id, third.Id)
    Assert.Equal("archive (2).bin", third.FileName)
    Assert.Equal("copy 3", File.ReadAllText third.SavePath)
    Assert.Equal<(int * int64 * string option) array>(
        [| (0, 0L, None); (0, 0L, Some "archive.bin"); (0, 0L, Some "archive.bin") |],
        observations.ToArray()
    )

[<Fact>]
let ``running queue restores active work and keeps individually paused tasks paused`` () =
    let tmp, destDir = tempWorkspace ()
    let dbPath = Path.Combine(tmp, "ray.db")
    let clock = ManualClock(DateTimeOffset(2030, 2, 1, 8, 0, 0, TimeSpan.Zero))
    use http = new HttpClient()

    let running, paused =
        use store = new TaskStore(dbPath)
        use manager = new DownloadManager(EngineSettings.defaults, store, http, clock)
        manager.Register(Http, noWorkUntilCanceled)
        manager.LoadPersisted()
        let queue = manager.CreateQueue "Active"
        let running = manager.Add("https://example.test/running", destDir, queueId = queue.Id)
        let paused = manager.Add("https://example.test/paused", destDir, queueId = queue.Id)
        manager.SetQueueRunning(queue.Id, true)
        manager.Pause(paused.Id)
        waitForState manager paused.Id Paused
        running.Id, paused.Id

    use store = new TaskStore(dbPath)
    use reopened = new DownloadManager(EngineSettings.defaults, store, http, clock)
    reopened.Register(Http, noWorkUntilCanceled)
    reopened.LoadPersisted()
    Assert.Equal(Running, status reopened running)
    Assert.Equal(Paused, status reopened paused)

[<Fact>]
let ``manual resume in a stopped queue waits for the actual active download slot`` () =
    let tmp, destDir = tempWorkspace ()
    let settings = { EngineSettings.defaults with MaxConcurrentTasks = 1 }
    use http = new HttpClient()
    use store = new TaskStore(Path.Combine(tmp, "ray.db"))
    use manager = new DownloadManager(settings, store, http)
    let release = TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
    manager.Register(Http, fun context ->
        if context.Info.Url.EndsWith("/first", StringComparison.Ordinal) then release.Task
        else noWorkUntilCanceled context)
    let queue = manager.CreateQueue "Manual"
    let first = manager.Add("https://example.test/first", destDir)
    let second = manager.Add("https://example.test/second", destDir, queueId = queue.Id, addOnly = true)
    try
        manager.Resume(second.Id)
        Assert.Equal(Queued, status manager second.Id)
        manager.Remove(first.Id, false)
        Assert.Equal(Queued, status manager second.Id)
        Assert.False((manager.Queues() |> List.find (fun item -> item.Id = queue.Id)).IsRunning)
    finally
        release.TrySetResult() |> ignore
    waitForState manager second.Id Running

[<Fact>]
let ``old SQLite schema upgrades and keeps legacy active task history paused`` () =
    let tmp, destDir = tempWorkspace ()
    use http = new HttpClient()
    let db = Path.Combine(tmp, "ray.db")
    let legacy =
        { Id = TaskId.create ()
          Url = "https://example.test/legacy.bin"
          FileName = "legacy.bin"
          SavePath = Path.Combine(destDir, "legacy.bin")
          State = Running
          Protocol = Http
          Progress = { Progress.empty with Downloaded = 42L }
          Error = None
          CreatedAt = DateTimeOffset.UtcNow }
    do
        use oldDatabase = new SqliteConnection($"Data Source={db};Pooling=False")
        oldDatabase.Open()
        use command = oldDatabase.CreateCommand()
        command.CommandText <-
            """
            CREATE TABLE tasks(id TEXT PRIMARY KEY,url TEXT NOT NULL,file_name TEXT NOT NULL,save_path TEXT NOT NULL,
                               protocol TEXT NOT NULL,state TEXT NOT NULL,downloaded INTEGER NOT NULL,total INTEGER,error TEXT,created_at TEXT NOT NULL);
            CREATE TABLE chunks(task_id TEXT NOT NULL,idx INTEGER NOT NULL,offset INTEGER NOT NULL,length INTEGER NOT NULL,completed INTEGER NOT NULL,PRIMARY KEY(task_id,idx));
            INSERT INTO tasks VALUES($id,$url,'legacy.bin',$path,'http','running',42,NULL,NULL,$created);
            INSERT INTO chunks VALUES($id,0,0,42,1);
            """
        command.Parameters.AddWithValue("$id", TaskId.toString legacy.Id) |> ignore
        command.Parameters.AddWithValue("$url", legacy.Url) |> ignore
        command.Parameters.AddWithValue("$path", legacy.SavePath) |> ignore
        command.Parameters.AddWithValue("$created", legacy.CreatedAt.ToString "o") |> ignore
        command.ExecuteNonQuery() |> ignore
    use store = new TaskStore(db)
    use manager = new DownloadManager(EngineSettings.defaults, store, http)
    manager.Register(Http, noWorkUntilCanceled)
    manager.LoadPersisted()
    Assert.Equal<TaskInfo>(
        { legacy with State = Paused },
        manager.QueueTasks(DownloadQueue.DefaultId) |> List.exactlyOne
    )
    Assert.Equal(42L, (store.LoadChunks legacy.Id |> List.exactlyOne).Length)
    Assert.Equal(None, store.ExpectedSha256 legacy.Id)
    Assert.False manager.ScannerSettings.Enabled
    Assert.Equal(0L, manager.Quota.LimitBytes)

[<Theory>]
[<InlineData(4)>]
[<InlineData(8)>]
let ``parallel reservations respect the aggregate bandwidth limit`` workers =
    let limiter = BandwidthLimiter()
    limiter.SetLimit(Some 100_000L)
    let elapsed = Diagnostics.Stopwatch.StartNew()
    let waits = Array.init workers (fun _ -> limiter.WaitAsync(100_000 / workers, CancellationToken.None) :> Task)
    Task.WaitAll waits
    Assert.InRange(elapsed.Elapsed.TotalSeconds, 0.97, 1.30)

[<Fact>]
let ``rate changes wake outstanding reservations and cancellation interrupts debt`` () =
    let limiter = BandwidthLimiter()
    limiter.SetLimit(Some 1L)
    use cts = new CancellationTokenSource()
    let canceled = limiter.WaitAsync(100, cts.Token)
    cts.Cancel()
    Assert.ThrowsAny<OperationCanceledException>(fun () -> canceled.GetAwaiter().GetResult()) |> ignore
    let fast = limiter.WaitAsync(100, CancellationToken.None)
    limiter.SetLimit(Some 100_000L)
    Assert.True(fast.Wait(1000))
    let slow = limiter.WaitAsync(20_000, CancellationToken.None)
    limiter.SetLimit(Some 1L)
    Assert.False(slow.Wait(300))
    limiter.SetLimit(None)
    Assert.True(slow.Wait(1000))

[<Fact>]
let ``manager applies initial and live bandwidth settings to MonoTorrent`` () =
    let tmp, dest = tempWorkspace ()
    let builder = MonoTorrent.Client.EngineSettingsBuilder()
    builder.CacheDirectory <- tmp
    builder.AllowPortForwarding <- false
    builder.AllowLocalPeerDiscovery <- false
    use engine = new MonoTorrent.Client.ClientEngine(builder.ToSettings())
    use http = new HttpClient()
    use store = new TaskStore(Path.Combine(tmp, "ray.db"))
    let settings = { EngineSettings.defaults with SaveDirectory = dest; SpeedLimitBytesPerSecond = Some 50_000L }
    use manager = new DownloadManager(settings, store, http, setTorrentRate = Ray.Torrent.TorrentDownload.setDownloadRate engine)
    Assert.Equal(50_000, engine.Settings.MaximumDownloadRate)
    manager.UpdateSettings { settings with SpeedLimitBytesPerSecond = Some 120_000L }
    Assert.Equal(120_000, engine.Settings.MaximumDownloadRate)
    manager.UpdateSettings { settings with SpeedLimitBytesPerSecond = None }
    Assert.Equal(0, engine.Settings.MaximumDownloadRate)

[<Fact>]
let ``concurrent unallocated disk writes preserve every block`` () =
    let tmp, _ = tempWorkspace ()
    let path = Path.Combine(tmp, "parallel.bin")
    let blocks = Array.init 256 (fun i -> Array.create 8192 (byte i))
    do
        use writer = new DiskWriter(path, None)
        Parallel.For(0, blocks.Length, fun i ->
            let index = (i * 101) % blocks.Length
            writer.WriteAsync(int64 index * 8192L, ReadOnlyMemory blocks[index], CancellationToken.None).GetAwaiter().GetResult())
        |> ignore
        writer.Flush()
    Assert.Equal<byte>(Array.concat blocks, File.ReadAllBytes path)

[<Fact>]
let ``progress notifications outnumber sqlite updates and pause flushes the last byte`` () =
    let tmp, dest = tempWorkspace ()
    let db = Path.Combine(tmp, "ray.db")
    let settings = { EngineSettings.defaults with SaveDirectory = dest }
    use finished = new ManualResetEventSlim(false)
    let mutable notifications = 0
    let id =
        use http = new HttpClient()
        use store = new TaskStore(db)
        use manager = new DownloadManager(settings, store, http)
        use audit = new SqliteConnection($"Data Source={db};Pooling=False")
        audit.Open()
        use command = audit.CreateCommand()
        command.CommandText <- """CREATE TABLE writes(n INTEGER);
            CREATE TRIGGER count_progress AFTER UPDATE ON tasks
            WHEN NEW.downloaded <> OLD.downloaded BEGIN INSERT INTO writes VALUES(1); END"""
        command.ExecuteNonQuery() |> ignore
        use subscription = manager.Events.Subscribe(function
            | TaskUpdated info when info.State = Running -> Interlocked.Increment(&notifications) |> ignore
            | _ -> ())
        manager.Register(Http, fun ctx -> task {
            ctx.Sink.SetTotal 2000L
            for _ in 1 .. 23 do
                for _ in 1 .. 64 do ctx.Sink.AddBytes 1L
                do! Task.Delay(105, ctx.Ct)
            finished.Set()
            do! Task.Delay(Timeout.Infinite, ctx.Ct) })
        let id = manager.Add("https://example.test/write.bin", dest).Id
        Assert.True(finished.Wait(10000))
        command.CommandText <- "SELECT COUNT(*) FROM writes"
        let writes = unbox<int64> (command.ExecuteScalar())
        Assert.InRange(writes, 1L, 2L)
        Assert.True(Volatile.Read(&notifications) >= 21)
        manager.Pause id
        Assert.True(SpinWait.SpinUntil((fun () -> (Assert.Single(manager.Snapshot())).State = Paused), 5000))
        id
    use http = new HttpClient()
    use store = new TaskStore(db)
    use manager = new DownloadManager(settings, store, http)
    manager.LoadPersisted()
    let restored = Assert.Single(manager.Snapshot())
    Assert.Equal(id, restored.Id)
    Assert.Equal(Paused, restored.State)
    Assert.Equal(1472L, restored.Progress.Downloaded)

[<Fact>]
let ``queue migration preserves order and emits a single completion per batch`` () =
    let tmp, dest = tempWorkspace ()
    let settings = { EngineSettings.defaults with SaveDirectory = dest }
    let db = Path.Combine(tmp, "queue.db")
    let ids, surviving =
        use http = new HttpClient()
        use store = new TaskStore(db)
        use manager = new DownloadManager(settings, store, http)
        let q = manager.CreateQueue "Before"
        let other = manager.CreateQueue "Other"
        manager.RenameQueue(q.Id, "After")
        Assert.Contains(manager.Queues(), fun item -> item.Id = q.Id && item.Name = "After")
        Assert.Throws<ArgumentException>(fun () -> manager.RenameQueue(q.Id, "Other")) |> ignore
        let add name queue = manager.Add("https://example.test/" + name, dest, queueId = queue, addOnly = true).Id
        let original = add "a" DownloadQueue.DefaultId
        let first = add "b" q.Id
        let second = add "c" q.Id
        let third = add "d" other.Id
        manager.MoveToQueue(third, q.Id)
        manager.MoveInQueue(second, -1)
        manager.DeleteQueue q.Id
        let expected = [ original; second; first; third ]
        Assert.True((expected = (manager.QueueTasks DownloadQueue.DefaultId |> List.map _.Id)), "migration order")
        manager.SetCompletionAction(DownloadQueue.DefaultId, OpenFolder)
        let notifications = ConcurrentQueue<DownloadQueue * string>()
        use subscription = manager.QueueCompleted.Subscribe notifications.Enqueue
        manager.Register(Http, fun session -> task { File.WriteAllText(session.Info.SavePath, "done") })
        manager.SetQueueRunning(DownloadQueue.DefaultId, true)
        Assert.True(SpinWait.SpinUntil((fun () -> notifications.Count = 1), 5000))
        manager.ResumeAll()
        let queue, path = Assert.Single(notifications)
        Assert.Equal(OpenFolder, queue.Completion)
        Assert.True(File.Exists path)
        expected, other.Id
    use http = new HttpClient()
    use store = new TaskStore(db)
    use manager = new DownloadManager(settings, store, http)
    manager.LoadPersisted()
    Assert.True((ids = (manager.QueueTasks DownloadQueue.DefaultId |> List.map _.Id)), "persisted order")
    Assert.Equal<Guid>([ DownloadQueue.DefaultId; surviving ], manager.Queues() |> List.map _.Id)
    Assert.Equal(OpenFolder, (manager.Queues()).Head.Completion)

[<Fact>]
let ``queue command preserves literal arguments after storing the action`` () =
    let path = Path.Combine(Path.GetTempPath(), "a & b (1).bin")
    let action = RunCommand("viewer.exe", ["--input"; "{file}"; "two words"; ""])
    match CompletionAction.decode (CompletionAction.encode action) with
    | RunCommand(exe, args) ->
        let start = Ray.App.Shell.commandStart exe args path
        Assert.False(start.UseShellExecute)
        Assert.Equal("viewer.exe", start.FileName)
        Assert.Equal<string>([| "--input"; path; "two words"; "" |], start.ArgumentList)
    | _ -> failwith "queue command was lost"
