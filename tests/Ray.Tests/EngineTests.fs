module Ray.Tests.EngineTests

open System
open System.Collections.Concurrent
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks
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
let ``legacy active task keeps its history and enters default queue paused`` () =
    let tmp, destDir = tempWorkspace ()
    use http = new HttpClient()
    use store = new TaskStore(Path.Combine(tmp, "ray.db"))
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
    store.Upsert legacy
    use manager = new DownloadManager(EngineSettings.defaults, store, http)
    manager.Register(Http, noWorkUntilCanceled)
    manager.LoadPersisted()
    Assert.Equal<TaskInfo>(
        { legacy with State = Paused },
        manager.QueueTasks(DownloadQueue.DefaultId) |> List.exactlyOne
    )
