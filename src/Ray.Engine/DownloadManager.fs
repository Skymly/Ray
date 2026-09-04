namespace Ray.Engine

open System
open System.Collections.Concurrent
open System.Diagnostics
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Ray.Core

type private Speedometer() =
    let samples = Collections.Generic.Queue<struct (int64 * int64)>()
    let mutable total = 0L
    let window = Stopwatch.Frequency * 2L

    member _.Add(n: int64) =
        let now = Stopwatch.GetTimestamp()

        lock samples (fun () ->
            samples.Enqueue(struct (now, n))
            total <- total + n

            let rec trim () =
                if samples.Count > 0 then
                    let struct (t, b) = samples.Peek()

                    if now - t > window then
                        samples.Dequeue() |> ignore
                        total <- total - b
                        trim ()

            trim ()

            if samples.Count = 0 then
                total <- 0L)

    member _.BytesPerSecond =
        lock samples (fun () ->
            if samples.Count = 0 then
                0L
            else
                let now = Stopwatch.GetTimestamp()
                let struct (t0, _) = samples.Peek()
                let dt = float (now - t0) / float Stopwatch.Frequency
                if dt <= 0.05 then 0L else int64 (float total / dt))

    member _.Reset() =
        lock samples (fun () ->
            samples.Clear()
            total <- 0L)

type private Runtime =
    { mutable Info: TaskInfo
      mutable Cts: CancellationTokenSource
      mutable Run: Task
      mutable Pausing: bool
      mutable Removed: bool
      Bytes: int64 ref
      Speed: Speedometer }

type DownloadManager(settings: EngineSettings, store: TaskStore, http: HttpClient) =
    let handlers = ConcurrentDictionary<Protocol, ProtocolHandler>()
    let tasks = ConcurrentDictionary<TaskId, Runtime>()
    let events = Event<EngineEvent>()
    let limiter = BandwidthLimiter()
    let gate = new SemaphoreSlim(max 1 settings.GlobalConnections, max 1 settings.GlobalConnections)
    let mutable current = settings

    do limiter.SetLimit settings.SpeedLimitBytesPerSecond

    let emit evt = events.Trigger evt

    let persist (info: TaskInfo) = store.Upsert info

    let publish (rt: Runtime) =
        if not rt.Removed then
            persist rt.Info
            emit (TaskUpdated rt.Info)

    let withInfo (rt: Runtime) (f: TaskInfo -> TaskInfo) =
        lock rt (fun () -> rt.Info <- f rt.Info)

    let mkSink (rt: Runtime) =
        let lastPub = Stopwatch.StartNew()

        let maybePub () =
            if lastPub.ElapsedMilliseconds >= 100L then
                lastPub.Restart()
                publish rt

        { new ISessionSink with
            member _.AddBytes n =
                let d = Interlocked.Add(rt.Bytes, n)
                rt.Speed.Add n

                withInfo rt (fun info ->
                    { info with
                        Progress =
                            { info.Progress with
                                Downloaded = d
                                BytesPerSecond = rt.Speed.BytesPerSecond } })

                maybePub ()

            member _.SetDownloaded n =
                let prev = Interlocked.Exchange(rt.Bytes, n)
                let delta = n - prev
                if delta > 0L then rt.Speed.Add delta

                withInfo rt (fun info ->
                    { info with
                        Progress =
                            { info.Progress with
                                Downloaded = n
                                BytesPerSecond =
                                    if delta > 0L then
                                        rt.Speed.BytesPerSecond
                                    else
                                        info.Progress.BytesPerSecond } })

                maybePub ()

            member _.SetTotal n =
                withInfo rt (fun info ->
                    { info with Progress = { info.Progress with Total = Some n } })
                maybePub ()

            member _.SetFileName name =
                withInfo rt (fun info -> { info with FileName = name })
                maybePub ()

            member _.SetSavePath path =
                withInfo rt (fun info ->
                    { info with
                        SavePath = path
                        FileName = Path.GetFileName path })
                maybePub ()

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

    member val Settings = current with get

    member _.Events = events.Publish

    member _.Register(protocol: Protocol, handler: ProtocolHandler) =
        handlers[protocol] <- handler

    member _.Snapshot() =
        tasks.Values
        |> Seq.map (fun r -> r.Info)
        |> Seq.sortBy (fun t -> t.CreatedAt)
        |> Seq.toList

    member this.LoadPersisted() =
        for info in store.LoadAll() do
            let recovered =
                match info.State with
                | Running -> { info with State = Paused }
                | other -> info

            if recovered.State = Running then ()
            persist recovered

            let rt =
                { Info = recovered
                  Cts = new CancellationTokenSource()
                  Run = Task.CompletedTask
                  Pausing = false
                  Removed = false
                  Bytes = ref recovered.Progress.Downloaded
                  Speed = Speedometer() }

            tasks[recovered.Id] <- rt
            emit (TaskAdded recovered)

    member private this.Launch(rt: Runtime) =
        rt.Pausing <- false
        rt.Cts <- new CancellationTokenSource()

        withInfo rt (fun info ->
            { info with
                State = Running
                Error = None })

        publish rt

        let work = task {
            try
                match handlers.TryGetValue rt.Info.Protocol with
                | false, _ -> failwith $"未注册协议处理器: {rt.Info.Protocol}"
                | true, handler ->
                    let ctx =
                        { Info = rt.Info
                          Settings = current
                          Store = store
                          Http = http
                          Limiter = limiter
                          Gate = gate
                          Sink = mkSink rt
                          Ct = rt.Cts.Token }

                    do! handler ctx

                    if not rt.Removed && not rt.Cts.IsCancellationRequested then
                        stopSpeed rt

                        withInfo rt (fun info ->
                            let downloaded =
                                match info.Progress.Total with
                                | Some t -> t
                                | None -> info.Progress.Downloaded

                            { info with
                                State = Completed
                                Progress =
                                    { info.Progress with
                                        Downloaded = downloaded
                                        BytesPerSecond = 0L
                                        Connections = 0 } })

                        publish rt
            with
            | :? OperationCanceledException
            | :? TaskCanceledException ->
                if not rt.Removed then
                    stopSpeed rt
                    let state = if rt.Pausing then Paused else Canceled
                    withInfo rt (fun info -> { info with State = state })
                    publish rt
            | ex ->
                if not rt.Removed then
                    stopSpeed rt

                    withInfo rt (fun info ->
                        { info with
                            State = Failed
                            Error = Some ex.Message })

                    publish rt
        }

        rt.Run <- work :> Task

    member this.Add(url: string, saveDir: string) =
        let trimmed = url.Trim()

        if String.IsNullOrWhiteSpace trimmed then
            invalidArg "url" "URL 为空"

        Directory.CreateDirectory saveDir |> ignore

        let protocol = ProtocolDetect.fromUrl trimmed
        let id = TaskId.create ()
        let fileName = FileNames.fromUrl trimmed
        let dest = FileNames.uniquePath (Path.Combine(saveDir, fileName))

        let progress =
            match FileNames.magnetSize trimmed with
            | Some n -> { Progress.empty with Total = Some n }
            | None -> Progress.empty

        let info =
            { Id = id
              Url = trimmed
              FileName = Path.GetFileName dest
              SavePath = dest
              Protocol = protocol
              State = Running
              Progress = progress
              Error = None
              CreatedAt = DateTimeOffset.Now }

        persist info

        let rt =
            { Info = info
              Cts = new CancellationTokenSource()
              Run = Task.CompletedTask
              Pausing = false
              Removed = false
              Bytes = ref 0L
              Speed = Speedometer() }

        tasks[id] <- rt
        emit (TaskAdded info)
        this.Launch rt
        info

    member this.Pause(id: TaskId) =
        match tasks.TryGetValue id with
        | false, _ -> ()
        | true, rt when rt.Info.State = Running ->
            rt.Pausing <- true

            try
                rt.Cts.Cancel()
            with _ ->
                ()
        | _ -> ()

    member this.Resume(id: TaskId) =
        match tasks.TryGetValue id with
        | false, _ -> ()
        | true, rt when rt.Info.State = Paused || rt.Info.State = Failed -> this.Launch rt
        | _ -> ()

    member this.Cancel(id: TaskId) =
        match tasks.TryGetValue id with
        | false, _ -> ()
        | true, rt ->
            rt.Pausing <- false

            try
                rt.Cts.Cancel()
            with _ ->
                ()

            if not rt.Removed && rt.Info.State <> Running then
                withInfo rt (fun info -> { info with State = Canceled })
                publish rt

    member this.Remove(id: TaskId, deleteFile: bool) =
        match tasks.TryGetValue id with
        | false, _ -> ()
        | true, rt ->
            rt.Removed <- true
            rt.Pausing <- false

            try
                rt.Cts.Cancel()
            with _ ->
                ()

            tasks.TryRemove id |> ignore
            store.Delete id

            if deleteFile && File.Exists rt.Info.SavePath then
                try
                    File.Delete rt.Info.SavePath
                with _ ->
                    ()

            emit (TaskRemoved id)

    member _.UpdateSettings(next: EngineSettings) =
        current <- next
        limiter.SetLimit next.SpeedLimitBytesPerSecond

    member _.Dispose() =
        for rt in tasks.Values do
            try
                rt.Cts.Cancel()
            with _ ->
                ()

        gate.Dispose()
        store.Dispose()

    interface IDisposable with
        member this.Dispose() = this.Dispose()
