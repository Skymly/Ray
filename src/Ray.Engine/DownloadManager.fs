namespace Ray.Engine

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open System.Text.Json
open Microsoft.Data.Sqlite
open Ray.Core

type private Speedometer() =
    let samples = Collections.Generic.Queue<struct (int64 * int64)>()
    let mutable total = 0L
    let window = Stopwatch.Frequency * 2L

    let trim now =
        let mutable expired = true
        while expired && samples.Count > 0 do
            let struct (time, bytes) = samples.Peek()
            expired <- now - time > window
            if expired then
                samples.Dequeue() |> ignore
                total <- total - bytes

    member _.Add(n: int64) =
        lock samples (fun () ->
            let now = Stopwatch.GetTimestamp()
            trim now
            samples.Enqueue(struct (now, n))
            total <- total + n)

    member _.BytesPerSecond =
        lock samples (fun () ->
            let now = Stopwatch.GetTimestamp()
            trim now
            if samples.Count = 0 then 0L
            else
                let struct (first, _) = samples.Peek()
                int64 (float total / max 1. (Stopwatch.GetElapsedTime(first, now).TotalSeconds)))

    member _.Reset() =
        lock samples (fun () ->
            samples.Clear()
            total <- 0L)

type private Runtime =
    { mutable Info: TaskInfo
      mutable Membership: QueueMembership
      mutable RequestContext: RequestContext
      mutable FileNameOverride: string option
      mutable ContextError: string option
      mutable Cts: CancellationTokenSource
      mutable Run: Task
      mutable StopAs: TaskState option
      mutable Removed: bool
      mutable DeleteFile: bool
      mutable ChunkReader: (unit -> Chunks.Snapshot array) option
      Speed: Speedometer }

type DownloadManager(settings: EngineSettings, store: TaskStore, http: HttpClient, ?timeProvider: TimeProvider,
                     ?setTorrentRate: int64 option -> unit) as this =
    let handlers = ConcurrentDictionary<Protocol, ProtocolHandler>()
    let tasks = Dictionary<TaskId, Runtime>()
    let active = Dictionary<TaskId, Runtime>()
    let events = Event<EngineEvent>()
    let queueCompleted = Event<DownloadQueue * string>()
    let queueChanged = Event<unit>()
    let limiter = BandwidthLimiter()
    let gate = new SemaphoreSlim(max 1 settings.GlobalConnections, max 1 settings.GlobalConnections)
    let scheduler = obj ()
    let clock = defaultArg timeProvider TimeProvider.System
    let quota = TrafficQuota(store, clock)
    let queueStore = new QueueStore(store.DatabasePath)
    let queues = Dictionary<Guid, QueueDefinition>()
    let mutable timer: ITimer option = None
    let mutable loaded = false
    let mutable closing = false
    let mutable current = EngineSettings.clamp settings

    let applyRate limit =
        setTorrentRate |> Option.iter (fun update -> update limit)
        limiter.SetLimit limit

    do
        applyRate current.SpeedLimitBytesPerSecond
        limiter.SetAccounting(fun bytes -> quota.Account bytes |> ignore)
        for definition in queueStore.LoadQueues() do
            queues.Add(definition.Queue.Id, definition)

    let emit evt = events.Trigger evt

    let persist (info: TaskInfo) = store.Upsert info

    let publish (rt: Runtime) =
        lock scheduler (fun () ->
            if not rt.Removed then
                let info = rt.Info
                persist { info with State = defaultArg rt.StopAs info.State }
                emit (TaskUpdated info))

    let withInfo (rt: Runtime) (f: TaskInfo -> TaskInfo) =
        lock rt (fun () -> rt.Info <- f rt.Info)

    let mkSink (rt: Runtime) =
        let ui = Stopwatch.StartNew()
        let disk = Stopwatch.StartNew()

        let maybePub () =
            let notify =
                lock rt (fun () ->
                    if disk.ElapsedMilliseconds >= 1800L then
                        store.SaveRunningProgress(rt.Info.Id, rt.Info.Progress.Downloaded)
                        disk.Restart()
                    if ui.ElapsedMilliseconds >= 100L then
                        ui.Restart()
                        true
                    else false)
            if notify then
                lock scheduler (fun () -> if not rt.Removed then emit (TaskUpdated rt.Info))

        let progress update =
            withInfo rt (fun info ->
                let bytes = update info.Progress.Downloaded
                let delta = bytes - info.Progress.Downloaded
                if delta > 0L then rt.Speed.Add delta
                { info with Progress = { info.Progress with Downloaded = bytes; BytesPerSecond = rt.Speed.BytesPerSecond } })
            maybePub ()
            if quota.Exhausted then this.PauseForQuota()

        let metadata update =
            let changed =
                lock rt (fun () ->
                    let next = update rt.Info
                    if next = rt.Info then false
                    else
                        rt.Info <- next
                        true)
            if changed then publish rt

        { new ISessionSink with
            member _.AddBytes n = progress ((+) n)
            member _.SetDownloaded n = progress (fun _ -> n)
            member _.SetTotal n =
                metadata (fun info -> { info with Progress = { info.Progress with Total = Some n } })
            member _.SetFileName name = metadata (fun info -> { info with FileName = name })
            member _.SetSavePath path =
                metadata (fun info -> { info with SavePath = path; FileName = Path.GetFileName path })

            member _.SetRate n =
                withInfo rt (fun info ->
                    { info with Progress = { info.Progress with BytesPerSecond = max 0L n } })
                maybePub ()

            member _.SetConnections n =
                withInfo rt (fun info ->
                    { info with Progress = { info.Progress with Connections = n } })
                maybePub () }

    let stopSpeed (rt: Runtime) =
        rt.Speed.Reset()

        withInfo rt (fun info ->
            { info with
                Progress =
                    { info.Progress with
                        BytesPerSecond = 0L
                        Connections = 0 } })

    let makeRuntime info membership requestContext fileNameOverride contextError =
        { Info = info
          Membership = membership
          RequestContext = requestContext
          FileNameOverride = fileNameOverride
          ContextError = contextError
          Cts = null
          Run = Task.CompletedTask
          StopAs = None
          Removed = false
          DeleteFile = false
          ChunkReader = None
          Speed = Speedometer() }

    let sameUrl (left: string) (right: string) =
        match Uri.TryCreate(left, UriKind.Absolute), Uri.TryCreate(right, UriKind.Absolute) with
        | (true, a), (true, b) when a.Scheme = Uri.UriSchemeHttp || a.Scheme = Uri.UriSchemeHttps || a.Scheme = Uri.UriSchemeFtp -> a.Equals b
        | _ -> String.Equals(left, right, StringComparison.OrdinalIgnoreCase)

    let normalizeSource protocol (trimmed: string) (context: RequestContext) =
        if (protocol = Http || protocol = Hls) && (RequestContext.tryHttpUri trimmed).IsNone then
            invalidArg "url" "请输入有效的 HTTP 或 HTTPS 下载地址"

        let trimmed, rawRequest =
            if protocol = Ftp && context.ProxyUrl <> "" then
                invalidArg "requestContext" "FTP 暂不支持任务代理，请清空代理配置"
            if protocol <> Ftp then trimmed, context
            else
                match Uri.TryCreate(trimmed, UriKind.Absolute) with
                | true, uri when uri.Scheme = "ftp" && uri.Host <> "" ->
                    let clean = UriBuilder(uri, UserName = "", Password = "", Fragment = "")
                    if uri.UserInfo = "" then clean.Uri.AbsoluteUri, context
                    elif context.Username <> "" || context.Password <> "" then
                        invalidArg "requestContext" "请在 FTP 地址或请求参数中选择一处填写凭据"
                    else
                        let parts = uri.UserInfo.Split(':', 2)
                        clean.Uri.AbsoluteUri,
                        { context with Username = Uri.UnescapeDataString parts[0]
                                       Password = if parts.Length > 1 then Uri.UnescapeDataString parts[1] else "" }
                | _ -> invalidArg "url" "请输入有效的 FTP 文件地址"
        let request =
            match RequestContext.validate rawRequest with
            | Ok context -> context
            | Error message -> invalidArg "requestContext" message
        trimmed, request

    let findDuplicate (url: string) (context: RequestContext) =
        tasks.Values
        |> Seq.tryFind (fun rt ->
            sameUrl rt.Info.Url url
            && String.Equals(rt.RequestContext.HlsVariantUrl, context.HlsVariantUrl, StringComparison.Ordinal)
            && rt.Info.State <> Completed
            && rt.Info.State <> Canceled)

    let deleteSaved (path: string) =
        try
            if File.Exists path then
                File.Delete path
            elif Directory.Exists path then
                Directory.Delete(path, true)
        with _ ->
            ()

    let queueDefinition queueId =
        match queues.TryGetValue queueId with
        | true, definition -> definition
        | _ -> invalidArg "queueId" "下载队列不存在"

    let validateQueueName exceptId (name: string) =
        let queueName = if isNull name then "" else name.Trim()
        if queueName.Length < 1 || queueName.Length > 80 then
            invalidArg "name" "队列名称需要包含 1–80 个字符"

        if queues.Values |> Seq.exists (fun q -> Some q.Queue.Id <> exceptId && String.Equals(q.Queue.Name, queueName, StringComparison.OrdinalIgnoreCase)) then
            invalidArg "name" "已存在同名队列"
        queueName

    let runtimesIn queueId =
        tasks.Values
        |> Seq.filter (fun rt -> rt.Membership.QueueId = queueId)
        |> Seq.sortBy (fun rt -> rt.Membership.Position)

    let nextPosition queueId =
        runtimesIn queueId
        |> Seq.fold (fun position rt -> max position rt.Membership.Position) 0L
        |> (+) 1L

    let saveQueueChanges definition (updates: (Runtime * QueueMembership) list) (resetTasks: (Runtime * TaskInfo) list) =
        queueStore.Save(definition, updates |> List.map (fun (rt, m) -> rt.Info.Id, m), resetTasks = (resetTasks |> List.map snd))
        definition |> Option.iter (fun value -> queues[value.Queue.Id] <- value)
        for rt, membership in updates do
            rt.Membership <- membership
        for rt, info in resetTasks do
            rt.Speed.Reset()
            withInfo rt (fun _ -> info)
            emit (TaskUpdated info)

    let saveQueueAndMemberships definition updates =
        saveQueueChanges definition updates []

    let stopRun (rt: Runtime) state =
        if not rt.Removed then persist { rt.Info with State = state }
        rt.StopAs <- Some state
        rt.Cts.CancelAsync() |> ignore

    let isBusy (error: SqliteException) =
        error.SqliteErrorCode = 5 || error.SqliteErrorCode = 6

    let safeError protocol (error: exn) =
        match error with
        | RequestFailure(message, _) -> message
        | _ when protocol = Torrent -> error.Message
        | _ -> "下载失败。请检查资源是否可用、网络连接和任务的请求配置。"

    let reservedPaths () =
        Seq.append tasks.Values active.Values
        |> Seq.map (fun rt -> rt.Info.SavePath)
        |> fun paths -> HashSet<string>(paths, StringComparer.OrdinalIgnoreCase)

    let reservePath (reserved: HashSet<string>) (saveDir: string) (fileName: string) =
        let stem = Path.GetFileNameWithoutExtension fileName
        let ext = Path.GetExtension fileName

        let rec choose n =
            let name = if n = 0 then fileName else $"{stem} ({n}){ext}"
            let candidate = Path.Combine(saveDir, name)
            if reserved.Contains candidate || File.Exists candidate || Directory.Exists candidate then choose (n + 1)
            else candidate

        let chosen = choose 0
        reserved.Add chosen |> ignore
        chosen

    member _.Settings = current

    member _.Quota = quota.Snapshot

    member _.ScannerSettings = FileScanner.load store
    member _.ConfigureScanner(settings: ScannerSettings) =
        store.WritePreference("scanner", JsonSerializer.Serialize(FileScanner.validate settings))
    member _.ScanOf(id: TaskId) =
        store.LoadScan id |> Option.map (fun json -> JsonSerializer.Deserialize<ScanOutcome> json)

    member private _.PauseForQuota() =
        lock scheduler (fun () ->
            if quota.Exhausted then
                for rt in active.Values do
                    if rt.StopAs.IsNone then
                        store.SetQuotaHold(rt.Info.Id, true)
                        stopRun rt Paused
            queueChanged.Trigger())

    member private this.UpdateQuota() =
        let renewed = quota.AdvancePeriod()
        if not quota.Exhausted then
            for id in store.QuotaHolds() do
                match tasks.TryGetValue id with
                | true, rt when not (active.ContainsKey id) ->
                    store.SetQuotaHold(id, false)
                    if rt.Info.State = Paused then
                        withInfo rt (fun info -> { info with State = Queued; Error = None })
                        publish rt
                | _ -> ()
            if renewed then queueChanged.Trigger()

    member this.ConfigureQuota(limit: int64, period: TimeSpan) =
        lock scheduler (fun () ->
            quota.Configure(limit, period)
            this.UpdateQuota()
            if quota.Exhausted then this.PauseForQuota()
            this.TryStartQueued()
            queueChanged.Trigger())

    member _.ReadPreference(key) = store.ReadPreference key
    member _.WritePreference(key, value) = store.WritePreference(key, value)

    member _.Categories() =
        store.ReadPreference "categories"
        |> Option.map Classification.parse
        |> Option.defaultValue Classification.defaults

    member _.SaveCategories(rules: FileCategory list) =
        store.WritePreference("categories", Classification.format (Classification.validate rules))

    member _.CategoryOf(id) = store.CategoryOf id

    member _.Events = events.Publish

    member _.QueueCompleted = queueCompleted.Publish

    member _.QueueChanged = queueChanged.Publish

    member _.Register(protocol: Protocol, handler: ProtocolHandler) =
        handlers[protocol] <- handler

    member _.Snapshot() =
        lock scheduler (fun () ->
            tasks.Values
            |> Seq.map (fun rt ->
                let info = rt.Info
                if info.Protocol <> Torrent && info.State = Running then
                    { info with Progress = { info.Progress with BytesPerSecond = rt.Speed.BytesPerSecond } }
                else info)
            |> Seq.sortBy (fun t -> t.CreatedAt)
            |> Seq.toList)

    member _.Queues() =
        lock scheduler (fun () ->
            queues.Values
            |> Seq.map _.Queue
            |> Seq.sortBy (fun q -> q.Id <> DownloadQueue.DefaultId, q.Name)
            |> Seq.toList)

    member _.QueueOf(id: TaskId) =
        lock scheduler (fun () ->
            match tasks.TryGetValue id with
            | true, rt -> rt.Membership.QueueId
            | _ -> DownloadQueue.DefaultId)

    member _.QueueTasks(queueId: Guid) =
        lock scheduler (fun () ->
            runtimesIn queueId |> Seq.map _.Info |> Seq.toList)

    member _.CreateQueue(name: string) =
        lock scheduler (fun () ->
            let queueName = validateQueueName None name
            let queue = { Id = Guid.NewGuid(); Name = queueName; IsRunning = false; Plan = None; Completion = NoAction }
            saveQueueAndMemberships (Some { Queue = queue; EvaluatedThrough = None }) []
            queueChanged.Trigger()
            queue)

    member _.RenameQueue(id, name) =
        lock scheduler (fun () ->
            if id = DownloadQueue.DefaultId then invalidArg "id" "默认队列不能重命名"
            let item = queueDefinition id
            let name = validateQueueName (Some id) name
            saveQueueAndMemberships (Some { item with Queue = { item.Queue with Name = name } }) []
            queueChanged.Trigger())

    member this.MoveToQueue(id, destination) =
        lock scheduler (fun () ->
            let queue = (queueDefinition destination).Queue
            let rt = tasks[id]
            if rt.Membership.QueueId <> destination then
                let membership = { rt.Membership with QueueId = destination; Position = nextPosition destination; ManualRun = false }
                saveQueueAndMemberships None [rt, membership]
                if rt.Info.State = Running && not queue.IsRunning then stopRun rt Queued
                queueChanged.Trigger()
                this.TryStartQueued())

    member this.DeleteQueue(id) =
        lock scheduler (fun () ->
            if id = DownloadQueue.DefaultId then invalidArg "id" "默认队列不能删除"
            queueDefinition id |> ignore
            let destination = DownloadQueue.DefaultId
            let start = nextPosition destination
            let moves =
                runtimesIn id |> Seq.mapi (fun i rt ->
                    rt, { rt.Membership with QueueId = destination; Position = start + int64 i; ManualRun = false }) |> Seq.toList
            queueStore.Save(None, moves |> List.map (fun (rt, m) -> rt.Info.Id, m), deleteQueue = id)
            let running = (queueDefinition destination).Queue.IsRunning
            for rt, membership in moves do
                rt.Membership <- membership
                if rt.Info.State = Running && not running then stopRun rt Queued
            queues.Remove id |> ignore
            queueChanged.Trigger()
            this.TryStartQueued())

    member _.SetCompletionAction(id, action) =
        lock scheduler (fun () ->
            match action with
            | RunCommand(exe, _) when String.IsNullOrWhiteSpace exe -> invalidArg "action" "请输入命令的程序路径"
            | _ -> ()
            let item = queueDefinition id
            saveQueueAndMemberships (Some { item with Queue = { item.Queue with Completion = action } }) []
            queueChanged.Trigger())

    member _.MoveInQueue(id: TaskId, offset: int) =
        lock scheduler (fun () ->
            match tasks.TryGetValue id with
            | true, rt when offset = -1 || offset = 1 ->
                let ordered = runtimesIn rt.Membership.QueueId |> Seq.toArray
                let index = ordered |> Array.findIndex (fun item -> item.Info.Id = id)
                let target = index + offset
                if target >= 0 && target < ordered.Length then
                    let other = ordered[target]
                    saveQueueAndMemberships None
                        [ rt, { rt.Membership with Position = other.Membership.Position }
                          other, { other.Membership with Position = rt.Membership.Position } ]
                    queueChanged.Trigger()
            | _ -> ())

    member private _.ApplyQueueRunning(definition: QueueDefinition, running: bool, redownload: bool) =
        let queueId = definition.Queue.Id
        let members = runtimesIn queueId |> Seq.toList
        let reserved = lazy (reservedPaths ())
        let changes =
            members
            |> List.map (fun rt ->
                let membership =
                    { rt.Membership with
                        Held = rt.Membership.Held && not running
                        ManualRun = false }

                if redownload && rt.Info.State = Completed && rt.Info.Protocol <> Torrent then
                    let baseName =
                        membership.RepeatFileName
                        |> Option.orElse rt.FileNameOverride
                        |> Option.defaultValue rt.Info.FileName
                        |> FileNames.sanitize
                    let saveDirectory = Path.GetDirectoryName rt.Info.SavePath
                    let saveDirectory = if String.IsNullOrEmpty saveDirectory then current.SaveDirectory else saveDirectory
                    let nextPath = reservePath reserved.Value saveDirectory baseName

                    rt, { membership with RepeatFileName = Some baseName },
                        Some { rt.Info with
                                   FileName = Path.GetFileName nextPath
                                   SavePath = nextPath
                                   State = Queued
                                   Progress = Progress.empty
                                   Error = None }
                else
                    rt, membership, None)

        let updates =
            changes |> List.choose (fun (rt, next, _) -> if next = rt.Membership then None else Some(rt, next))
        let resets = changes |> List.choose (fun (rt, _, reset) -> reset |> Option.map (fun info -> rt, info))
        saveQueueChanges (Some { definition with Queue = { definition.Queue with IsRunning = running } }) updates resets

        if not running then
            for rt in members do
                if rt.Info.State = Running && rt.StopAs.IsNone then
                    stopRun rt Queued

        queueChanged.Trigger()

    member this.SetQueueRunning(queueId: Guid, running: bool) =
        lock scheduler (fun () ->
            this.ApplyQueueRunning(queueDefinition queueId, running, false)
            this.TryStartQueued())

    member _.SetQueuePlan(queueId: Guid, plan: QueuePlan option) =
        lock scheduler (fun () ->
            plan |> Option.iter QueueSchedule.validate
            let definition = queueDefinition queueId
            let through = plan |> Option.map (fun _ -> clock.GetUtcNow())
            saveQueueAndMemberships (Some { Queue = { definition.Queue with Plan = plan }; EvaluatedThrough = through }) []
            queueChanged.Trigger())

    member private this.EvaluateSchedules(resuming: bool) =
        let now = clock.GetUtcNow()
        for definition in queues.Values |> Seq.toArray do
            match definition.Queue.Plan, definition.EvaluatedThrough with
            | Some plan, Some through ->
                let start = QueueSchedule.due now through plan.StartAt plan.RepeatEvery
                let stop = plan.StopAt |> Option.bind (fun time -> QueueSchedule.due now through time plan.RepeatEvery)

                let action =
                    match start, stop with
                    | _, Some _ when resuming -> Some false
                    | Some time, Some stopTime -> Some(time > stopTime)
                    | Some _, None when not resuming -> Some true
                    | None, Some _ -> Some false
                    | _ -> None

                match action with
                | Some running ->
                    let redownload = running && not resuming && plan.RedownloadCompleted
                    this.ApplyQueueRunning({ definition with EvaluatedThrough = Some now }, running, redownload)
                | None when resuming && now > through ->
                    saveQueueAndMemberships (Some { definition with EvaluatedThrough = Some now }) []
                | _ -> ()
            | _ -> ()

    member this.LoadPersisted() =
        lock scheduler (fun () ->
            if not loaded then
                let memberships = queueStore.LoadMembership()
                let quotaHolds = store.QuotaHolds() |> Set.ofList
                let legacy = ResizeArray<TaskId * QueueMembership>()
                let mutable legacyPosition =
                    memberships.Values
                    |> Seq.filter (fun membership -> membership.QueueId = DownloadQueue.DefaultId)
                    |> Seq.fold (fun highest membership -> max highest membership.Position) 0L

                for info in store.LoadAll() do
                    let memberInfo = memberships.TryFind info.Id
                    let membership =
                        match memberInfo with
                        | Some membership -> membership
                        | None ->
                            legacyPosition <- legacyPosition + 1L
                            let value =
                                { QueueId = DownloadQueue.DefaultId
                                  Position = legacyPosition
                                  Held = false
                                  ManualRun = false
                                  RepeatFileName = None }
                            legacy.Add(info.Id, value)
                            value

                    let recovered =
                        match info.State, memberInfo with
                        | _, _ when quotaHolds.Contains info.Id -> { info with State = Paused; Error = Some "流量配额已用尽，等待新周期" }
                        | (Running | Queued), None -> { info with State = Paused }
                        | Running, Some _ -> { info with State = Queued }
                        | _ -> info

                    let request, fileName, contextError, recoveredInfo =
                        try
                            let request, fileName = store.LoadRequestOptions(info.Id)
                            request, fileName, None, recovered
                        with :? InvalidOperationException ->
                            let message = "无法读取此任务的受保护请求配置，请移除任务后重新添加。"
                            RequestContext.empty, None, Some message, { recovered with State = Failed; Error = Some message }

                    if recoveredInfo <> info then persist recoveredInfo
                    tasks[info.Id] <- makeRuntime recoveredInfo membership request fileName contextError
                    emit (TaskAdded recoveredInfo)

                if legacy.Count > 0 then queueStore.Save(None, List.ofSeq legacy)
                this.UpdateQuota()
                this.EvaluateSchedules(true)
                loaded <- true
                this.TryStartQueued()
                let period = TimeSpan.FromSeconds 1.
                timer <- Some(clock.CreateTimer(TimerCallback(fun _ ->
                    lock scheduler (fun () ->
                        if not closing then
                            try
                                this.UpdateQuota()
                                this.EvaluateSchedules(false)
                                this.TryStartQueued()
                            with :? SqliteException as error when isBusy error -> ())), null, period, period)))

    member private this.Launch(rt: Runtime) =
        let id = rt.Info.Id
        if this.ScannerSettings.Enabled then
            store.SaveScan(id, JsonSerializer.Serialize(FileScanner.outcome "pending" "等待下载完成后扫描"))
        elif (store.LoadScan id).IsSome then
            store.SaveScan(id, JsonSerializer.Serialize(FileScanner.outcome "not-run" "本次未启用扫描"))
        let info = { rt.Info with State = Running; Error = None }
        persist info
        rt.StopAs <- None
        let cts = new CancellationTokenSource()
        rt.Cts <- cts
        active.Add(id, rt)
        withInfo rt (fun _ -> info)

        let context =
            { Info = rt.Info
              RequestContext = rt.RequestContext
              FileNameOverride = Option.orElse rt.FileNameOverride rt.Membership.RepeatFileName
              ObserveChunks = fun reader -> lock rt (fun () -> rt.ChunkReader <- Some reader)
              ResolveDestination = fun suggested ->
                  lock scheduler (fun () ->
                      if rt.FileNameOverride.IsSome || rt.Membership.RepeatFileName.IsSome
                         || rt.Info.Progress.Downloaded > 0L || File.Exists rt.Info.SavePath
                         || not (store.LoadChunks id).IsEmpty then rt.Info.SavePath
                      else
                          let suggested = FileNames.sanitize suggested
                          let directoryOverride, categoryChoice =
                              store.LoadSaveChoices id
                              |> Option.defaultValue (Some(Path.GetDirectoryName rt.Info.SavePath), store.CategoryOf id)
                          let category = Classification.choose (this.Categories()) categoryChoice suggested
                          let directory =
                              directoryOverride
                              |> Option.orElse (category |> Option.map (fun rule -> rule.Directory) |> Option.filter ((<>) ""))
                              |> Option.defaultValue (Path.GetDirectoryName rt.Info.SavePath)
                          let reserved =
                              tasks.Values |> Seq.filter (fun value -> value.Info.Id <> id) |> Seq.map (fun value -> value.Info.SavePath)
                              |> fun paths -> HashSet<string>(paths, StringComparer.OrdinalIgnoreCase)
                          let path = reservePath reserved directory suggested
                          store.SetCategory(id, category |> Option.map (fun rule -> rule.Name) |> Option.defaultValue "")
                          withInfo rt (fun info -> { info with SavePath = path; FileName = Path.GetFileName path })
                          persist rt.Info
                          path)
              Settings = current
              Store = store
              Http = http
              Limiter = limiter
              Gate = gate
              Sink = mkSink rt
              Ct = cts.Token }

        let run () = task {
            let mutable failure = None
            try
                match handlers.TryGetValue context.Info.Protocol with
                | true, handler -> do! handler context
                | _ -> failure <- Some "没有对应的下载协议处理器"
                context.Ct.ThrowIfCancellationRequested()
                match failure, store.ExpectedSha256 id with
                | None, Some expected ->
                    use stream = File.OpenRead rt.Info.SavePath
                    let! digest = Security.Cryptography.SHA256.HashDataAsync(stream, context.Ct)
                    let actual = Convert.ToHexString digest
                    if not (String.Equals(actual, expected, StringComparison.OrdinalIgnoreCase)) then
                        store.ClearHlsCheckpoint id
                        store.SaveChunks(id, [])
                        store.SaveHttpSource(id, None)
                        failure <- Some $"SHA-256 校验失败：预期 {expected}，实际 {actual}"
                | _ -> ()
                let scanner = this.ScannerSettings
                if failure.IsNone && scanner.Enabled then
                    store.SaveScan(id, JsonSerializer.Serialize(FileScanner.outcome "pending" "正在扫描…"))
                    publish rt
                    let! result = FileScanner.scan scanner rt.Info.SavePath context.Ct
                    store.SaveScan(id, JsonSerializer.Serialize result)
                    if result.Status <> "passed" then failure <- Some result.Message
                elif not scanner.Enabled && (store.LoadScan id).IsSome then
                    store.SaveScan(id, JsonSerializer.Serialize(FileScanner.outcome "not-run" "本次未启用扫描"))
            with ex ->
                failure <- Some(safeError context.Info.Protocol ex)

            lock scheduler (fun () ->
                try
                    if rt.Removed then
                        store.Delete id
                        if rt.DeleteFile then deleteSaved rt.Info.SavePath
                    else
                        stopSpeed rt
                        let state, error =
                            match rt.StopAs, failure with
                            | Some Paused, _ when store.QuotaHolds() |> List.contains id -> Paused, Some "流量配额已用尽，等待新周期"
                            | Some state, _ -> state, None
                            | None, Some message -> Failed, Some message
                            | None, None -> Completed, None

                        withInfo rt (fun info ->
                            let progress =
                                if state = Completed then
                                    { info.Progress with Downloaded = defaultArg info.Progress.Total info.Progress.Downloaded }
                                else
                                    info.Progress

                            { info with State = state; Error = error; Progress = progress })

                        if state <> Queued && rt.Membership.ManualRun then
                            saveQueueAndMemberships None [ rt, { rt.Membership with ManualRun = false } ]

                        publish rt
                        if state = Completed && not closing then
                            let queue = (queueDefinition rt.Membership.QueueId).Queue
                            if queue.Completion <> NoAction && runtimesIn queue.Id |> Seq.forall (fun memberRt ->
                                memberRt.Info.State = Completed || memberRt.Info.State = Canceled) then
                                queueCompleted.Trigger(queue, rt.Info.SavePath)
                finally
                    rt.ChunkReader <- None
                    active.Remove id |> ignore
                    cts.Dispose()
                    rt.Cts <- null
                    this.TryStartQueued())
        }

        rt.Run <- Task.Run(Func<Task>(fun () -> run () :> Task))
        emit (TaskUpdated info)

    member private this.TryStartQueued() =
        let slots = current.MaxConcurrentTasks - active.Count
        if not closing && not quota.Exhausted && slots > 0 then
            let candidates =
                tasks.Values
                |> Seq.filter (fun rt ->
                    rt.Info.State = Queued
                    && rt.ContextError.IsNone
                    && not (active.ContainsKey rt.Info.Id)
                    && not rt.Membership.Held
                    && (rt.Membership.ManualRun || (queueDefinition rt.Membership.QueueId).Queue.IsRunning))
                |> Seq.sortBy (fun rt -> rt.Membership.Position, rt.Info.CreatedAt)
                |> Seq.truncate slots
                |> Seq.toArray

            for rt in candidates do
                try this.Launch rt
                with :? SqliteException as error when isBusy error -> ()

    member this.Add
        (url: string, saveDir: string, ?queueId: Guid, ?addOnly: bool, ?fileName: string,
         ?requestContext: RequestContext, ?protocol: Protocol, ?expectedSha256: string, ?category: string) =
        lock scheduler (fun () ->
            if closing then invalidOp "Ray 正在退出"
            let trimmed = if isNull url then "" else url.Trim()
            if String.IsNullOrWhiteSpace trimmed then invalidArg "url" "URL 为空"
            let expectedHash =
                expectedSha256
                |> Option.map (fun value -> value.Trim().ToUpperInvariant())
                |> Option.filter ((<>) "")
            if expectedHash |> Option.exists (fun value -> value.Length <> 64 || not (Seq.forall Uri.IsHexDigit value)) then
                invalidArg "expectedSha256" "预期 SHA-256 必须是 64 位十六进制字符串"

            let selectedQueue = defaultArg queueId DownloadQueue.DefaultId
            queueDefinition selectedQueue |> ignore
            let protocol = protocol |> Option.defaultWith (fun () -> ProtocolDetect.fromUrl trimmed)
            let trimmed, request = normalizeSource protocol trimmed (defaultArg requestContext RequestContext.empty)

            match findDuplicate trimmed request with
            | Some _ -> invalidOp "任务已在列表中"
            | None -> ()

            let overrideName =
                fileName
                |> Option.filter (String.IsNullOrWhiteSpace >> not)
                |> Option.map FileNames.sanitize

            let name = overrideName |> Option.defaultWith (fun () -> FileNames.fromUrl trimmed)
            let directoryOverride = if String.IsNullOrWhiteSpace saveDir then None else Some(Path.GetFullPath saveDir)
            let selectedCategory = Classification.choose (this.Categories()) category name
            let saveDir =
                if not (String.IsNullOrWhiteSpace saveDir) then saveDir
                else selectedCategory |> Option.map (fun rule -> rule.Directory) |> Option.filter ((<>) "") |> Option.defaultValue current.SaveDirectory
            Directory.CreateDirectory saveDir |> ignore
            let dest = reservePath (reservedPaths ()) (Path.GetFullPath saveDir) name
            let progress = { Progress.empty with Total = FileNames.magnetSize trimmed }
            let membership =
                { QueueId = selectedQueue
                  Position = nextPosition selectedQueue
                  Held = defaultArg addOnly false
                  ManualRun = false
                  RepeatFileName = None }

            let info =
                { Id = TaskId.create ()
                  Url = trimmed
                  FileName = Path.GetFileName dest
                  SavePath = dest
                  Protocol = protocol
                  State = Queued
                  Progress = progress
                  Error = None
                  CreatedAt = clock.GetUtcNow() }

            store.Upsert(info, request, membership.QueueId, membership.Position, membership.Held,
                         ?fileNameOverride = overrideName, ?expectedSha256 = expectedHash,
                         ?category = (selectedCategory |> Option.map _.Name),
                         ?directoryOverride = directoryOverride, ?categoryChoice = category)
            let rt = makeRuntime info membership request overrideName None
            tasks.Add(info.Id, rt)
            emit (TaskAdded info)
            queueChanged.Trigger()
            this.TryStartQueued()
            rt.Info)

    member _.ChunkMap(id: TaskId) =
        lock scheduler (fun () ->
            match tasks.TryGetValue id with
            | true, rt when rt.Info.Protocol = Http ->
                match lock rt (fun () -> rt.ChunkReader) with
                | Some read -> read ()
                | None ->
                    store.LoadChunks id |> Seq.sortBy _.Offset |> Seq.map (fun c ->
                        { Chunks.Snapshot.Offset = c.Offset; Chunks.Size = c.Length
                          Chunks.WrittenBytes = if c.Completed then c.Length else 0L
                          Chunks.Activity = if c.Completed then Chunks.Written else Chunks.Pending }) |> Seq.toArray
            | _ -> [||])

    member private _.LocalTask(id: TaskId) =
        lock scheduler (fun () ->
            let info = tasks[id].Info
            if info.State = Running || info.State = Queued then invalidOp "请先暂停任务或等待下载完成"
            info)

    member this.HashFile(id: TaskId, ct: CancellationToken) = task {
        let info = this.LocalTask id
        use stream = new FileStream(info.SavePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536,
                                    FileOptions.Asynchronous ||| FileOptions.SequentialScan)
        let! bytes = Security.Cryptography.SHA256.HashDataAsync(stream, ct)
        return Convert.ToHexString bytes
    }

    member this.Rescan(id: TaskId, ct: CancellationToken) = task {
        let info = this.LocalTask id
        let settings = this.ScannerSettings
        if not settings.Enabled then invalidOp "请先在下载工具中启用本地扫描器"
        let! result = FileScanner.scan settings info.SavePath ct
        lock scheduler (fun () ->
            match tasks.TryGetValue id with
            | true, rt when rt.Info = info && not closing ->
                store.SaveScan(id, JsonSerializer.Serialize result)
                emit (TaskUpdated rt.Info)
            | _ -> ())
        return result
    }

    member _.UpdateSource(id: TaskId, url: string, ?requestContext: RequestContext) =
        lock scheduler (fun () ->
            let rt = tasks[id]
            if active.ContainsKey id || not (List.contains rt.Info.State [Paused; Failed]) || rt.Info.Protocol = Torrent then
                invalidOp "只能更换已暂停或失败的 HTTP、FTP 或 HLS 任务地址"
            let retained =
                match Uri.TryCreate(rt.Info.Url, UriKind.Absolute), Uri.TryCreate(url, UriKind.Absolute) with
                | (true, oldUri), (true, newUri) when RequestContext.sameOrigin oldUri newUri -> rt.RequestContext
                | _ -> RequestContext.empty
            let url, context = normalizeSource rt.Info.Protocol (url.Trim()) (defaultArg requestContext retained)
            if tasks.Values |> Seq.exists (fun other ->
                other.Info.Id <> id && sameUrl url other.Info.Url && other.RequestContext.HlsVariantUrl = context.HlsVariantUrl
                && other.Info.State <> Completed && other.Info.State <> Canceled) then invalidOp "任务已在列表中"
            let name = Path.GetFileName rt.Info.SavePath
            store.UpdateSource(id, url, context, name)
            rt.RequestContext <- context
            rt.ContextError <- None
            rt.FileNameOverride <- Some name
            withInfo rt (fun info -> { info with Url = url })
            emit (TaskUpdated rt.Info))

    member _.Pause(id: TaskId) =
        lock scheduler (fun () ->
            store.SetQuotaHold(id, false)
            match tasks.TryGetValue id with
            | true, rt when rt.Info.State = Running -> stopRun rt Paused
            | true, rt when rt.Info.State = Queued ->
                if rt.Membership.ManualRun then
                    saveQueueAndMemberships None [ rt, { rt.Membership with ManualRun = false } ]
                withInfo rt (fun info -> { info with State = Paused })
                publish rt
            | _ -> ())

    member this.Resume(id: TaskId) =
        lock scheduler (fun () ->
            match tasks.TryGetValue id with
            | true, _ when quota.Exhausted -> ()
            | true, rt when rt.ContextError.IsNone && (rt.Info.State = Paused || rt.Info.State = Failed || rt.Info.State = Queued) ->
                let membership =
                    { rt.Membership with
                        Held = false
                        ManualRun = not (queueDefinition rt.Membership.QueueId).Queue.IsRunning }
                if membership <> rt.Membership then saveQueueAndMemberships None [ rt, membership ]
                withInfo rt (fun info -> { info with State = Queued; Error = None })
                publish rt
                this.TryStartQueued()
            | _ -> ())

    member this.Cancel(id: TaskId) =
        lock scheduler (fun () ->
            store.SetQuotaHold(id, false)
            match tasks.TryGetValue id with
            | true, rt when rt.Info.State = Running -> stopRun rt Canceled
            | true, rt when rt.Info.State <> Completed ->
                if rt.Membership.ManualRun then saveQueueAndMemberships None [ rt, { rt.Membership with ManualRun = false } ]
                withInfo rt (fun info -> { info with State = Canceled })
                publish rt
                this.TryStartQueued()
            | _ -> ())

    member this.Remove(id: TaskId, deleteFile: bool) =
        lock scheduler (fun () ->
            match tasks.TryGetValue id with
            | true, rt ->
                store.Delete id
                rt.Removed <- true
                rt.DeleteFile <- deleteFile
                tasks.Remove id |> ignore
                if active.ContainsKey id then
                    stopRun rt Canceled
                elif deleteFile then
                    deleteSaved rt.Info.SavePath
                emit (TaskRemoved id)
                queueChanged.Trigger()
                this.TryStartQueued()
            | _ -> ())

    member this.PauseAll() =
        lock scheduler (fun () ->
            for id in tasks.Keys |> Seq.toArray do this.Pause id)

    member this.ResumeAll() =
        lock scheduler (fun () ->
            for info in this.Snapshot() do
                if info.State = Paused || info.State = Failed then this.Resume info.Id)

    member this.ClearCompleted() =
        for info in this.Snapshot() do
            if info.State = Completed then this.Remove(info.Id, false)

    member this.UpdateSettings(next: EngineSettings) =
        lock scheduler (fun () ->
            let next = EngineSettings.clamp next
            if current.SpeedLimitBytesPerSecond <> next.SpeedLimitBytesPerSecond then
                applyRate next.SpeedLimitBytesPerSecond
            current <- next
            this.TryStartQueued())

    member _.Dispose() =
        let work =
            lock scheduler (fun () ->
                if closing then
                    None
                else
                    closing <- true
                    timer |> Option.iter _.Dispose()
                    timer <- None
                    for rt in active.Values do
                        if rt.StopAs.IsNone then stopRun rt Queued
                    Some(active.Values |> Seq.map _.Run |> Seq.toArray))

        match work with
        | Some activeWork ->
            try
                Task.WhenAll(activeWork).GetAwaiter().GetResult()
            finally
                gate.Dispose()
                (queueStore :> IDisposable).Dispose()
                store.Dispose()
        | None -> ()

    interface IDisposable with
        member this.Dispose() = this.Dispose()
