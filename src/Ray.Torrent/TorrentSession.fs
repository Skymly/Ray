namespace Ray.Torrent

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open MonoTorrent
open MonoTorrent.Client
open Ray.Core
open Ray.Engine

module TorrentDownload =
    let mutable private warmupCts = new CancellationTokenSource()

    let createEngine (cacheDir: string) =
        Directory.CreateDirectory cacheDir |> ignore

        let listen = Dictionary<string, IPEndPoint>()
        listen["ipv4"] <- IPEndPoint(IPAddress.Any, 0)

        let settings =
            EngineSettingsBuilder(
                AllowLocalPeerDiscovery = true,
                AllowPortForwarding = true,
                AutoSaveLoadDhtCache = true,
                AutoSaveLoadFastResume = true,
                AutoSaveLoadMagnetLinkMetadata = true,
                CacheDirectory = cacheDir,
                DhtEndPoint = IPEndPoint(IPAddress.Any, 0),
                ListenEndPoints = listen,
                ConnectionTimeout = TimeSpan.FromSeconds 7.0,
                MaximumConnections = 200,
                MaximumHalfOpenConnections = 32,
                MaximumOpenFiles = 32
            )
                .ToSettings()

        let engine = new ClientEngine(settings)

        try
            warmupCts.Cancel()
        with _ ->
            ()

        warmupCts <- new CancellationTokenSource()
        let token = warmupCts.Token

        // Start DHT bootstrap at app launch so the first magnet does not wait
        // on router DNS / routing-table fill. Cancelled when a real torrent starts.
        task {
            try
                let dummy =
                    MagnetLink.Parse "magnet:?xt=urn:btih:0123456789abcdef0123456789abcdef01234567"

                let! _ = engine.DownloadMetadataAsync(dummy, token)
                ()
            with _ ->
                ()
        }
        |> ignore

        engine

    let setDownloadRate (engine: ClientEngine) (limit: int64 option) =
        let rate = defaultArg limit 0L |> min (int64 Int32.MaxValue) |> int
        if engine.Settings.MaximumDownloadRate <> rate then
            let builder = EngineSettingsBuilder(engine.Settings)
            builder.MaximumDownloadRate <- rate
            engine.UpdateSettingsAsync(builder.ToSettings()).GetAwaiter().GetResult()

    let private sameTorrent (manager: TorrentManager) (url: string) =
        if url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) then
            try
                let link = MagnetLink.Parse url
                manager.InfoHashes = link.InfoHashes
            with _ ->
                false
        else
            let name = Path.GetFileName url
            (not (isNull manager.Torrent) && manager.Torrent.Name = name)
            || (not (String.IsNullOrEmpty manager.MetadataPath)
                && manager.MetadataPath.EndsWith(name, StringComparison.OrdinalIgnoreCase))

    let private addTrackers (manager: TorrentManager) =
        let existing =
            manager.TrackerManager.Tiers
            |> Seq.collect (fun tier -> tier.Trackers)
            |> Seq.map (fun tracker -> tracker.Uri.ToString())
            |> Seq.toList

        // Only top up trackers for .torrent files (magnet links already got
        // their full set via sanitizeMagnetWith). Cap the manager's total at
        // maxAnnounce so MonoTorrent 3.0.2's AddTrackerAsync ReusableTask
        // double-complete bug stays away.
        let room = max 0 (Trackers.maxAnnounce - existing.Length)

        if room = 0 then
            ()
        else
            let cacheDir = EngineSettings.appDataDirectory ()
            let candidates = Array.append Trackers.extra (TrackerList.cached cacheDir)

            let toAdd =
                Trackers.missing candidates existing
                |> Array.truncate room

            for tr in toAdd do
                try
                    manager.TrackerManager.AddTrackerAsync(Uri tr).GetAwaiter().GetResult()
                    |> ignore
                with _ ->
                    ()

    let private exceptionChain (ex: exn) =
        let rec loop (e: exn) (acc: string list) =
            if isNull e then
                acc
            else
                let msg =
                    if String.IsNullOrWhiteSpace e.Message then
                        e.GetType().Name
                    else
                        e.Message

                let next =
                    match acc with
                    | prev :: _ when prev = msg -> acc
                    | _ -> msg :: acc

                match e with
                | :? AggregateException as agg when not (isNull agg.InnerExceptions) ->
                    agg.InnerExceptions
                    |> Seq.cast<exn>
                    |> Seq.fold (fun a inner -> loop inner a) next
                | _ -> loop e.InnerException next

        loop ex []
        |> List.rev
        |> String.concat " → "

    let private formatError (manager: TorrentManager) =
        let err = manager.Error

        if isNull (box err) then
            "BitTorrent 引擎进入错误状态"
        else
            let reason =
                match err.Reason with
                | Reason.WriteFailure -> "写入失败"
                | Reason.ReadFailure -> "读取失败"
                | other -> string other

            let detail =
                if isNull err.Exception then
                    ""
                else
                    exceptionChain err.Exception

            if detail = "" then reason else $"{reason}: {detail}"

    let private downloadedBytes (manager: TorrentManager) =
        let fromProgress =
            if isNull manager.Torrent then
                0L
            else
                int64 (Math.Round(manager.Progress / 100.0 * float manager.Torrent.Size))

        let fromMonitor =
            try
                manager.Monitor.DataBytesReceived
            with _ ->
                0L

        max 0L (max fromProgress fromMonitor)

    let private applyPaths (manager: TorrentManager) (ctx: SessionContext) =
        if isNull manager.Torrent then
            ()
        else
            ctx.Sink.SetTotal manager.Torrent.Size

            if manager.Files.Count = 1 then
                let file = manager.Files[0]
                let path =
                    if not (String.IsNullOrWhiteSpace file.DownloadCompleteFullPath) then
                        file.DownloadCompleteFullPath
                    else
                        file.FullPath

                if not (String.IsNullOrWhiteSpace path) then
                    ctx.Sink.SetSavePath path
            elif ctx.FileNameOverride.IsSome then
                ctx.Sink.SetSavePath ctx.Info.SavePath
            elif not (String.IsNullOrWhiteSpace manager.ContainingDirectory) then
                ctx.Sink.SetSavePath manager.ContainingDirectory

    let private displayName (manager: TorrentManager) (ctx: SessionContext) =
        if ctx.FileNameOverride.IsSome then
            Path.GetFileName ctx.Info.SavePath
        elif not (String.IsNullOrWhiteSpace manager.Name) && manager.Name <> "metadata" then
            manager.Name
        else
            ctx.Info.FileName

    let private applyMagnetHint (url: string) (ctx: SessionContext) =
        if url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) then
            try
                let link = MagnetLink.Parse url

                if not (String.IsNullOrWhiteSpace link.Name) then
                    ctx.Sink.SetFileName link.Name

                if link.Size.HasValue && link.Size.Value > 0L then
                    ctx.Sink.SetTotal link.Size.Value
            with _ ->
                ()

    let private report (manager: TorrentManager) (ctx: SessionContext) =
        ctx.Sink.SetFileName (displayName manager ctx)
        applyPaths manager ctx
        ctx.Sink.SetDownloaded (downloadedBytes manager)

        let rate =
            try
                int64 manager.Monitor.DownloadRate
            with _ ->
                0L

        ctx.Sink.SetRate rate
        ctx.Sink.SetConnections manager.OpenConnections

    let private ensureStarted (manager: TorrentManager) =
        task {
            match manager.State with
            | TorrentState.Downloading
            | TorrentState.Seeding
            | TorrentState.Metadata
            | TorrentState.Hashing
            | TorrentState.HashingPaused
            | TorrentState.Starting -> ()
            | TorrentState.Error
            | TorrentState.Stopped
            | TorrentState.Paused -> do! manager.StartAsync()
            | TorrentState.Stopping ->
                do! manager.StopAsync()
                do! manager.StartAsync()
            | _ -> do! manager.StartAsync()
        }

    let private swapInTorrent (engine: ClientEngine) (manager: TorrentManager) (torrent: Torrent) (saveDir: string) = task {
        try
            do! manager.StopAsync(TimeSpan.FromSeconds 2.0)
        with _ ->
            ()

        try
            let! _ = engine.RemoveAsync(manager, RemoveMode.KeepAllData)
            ()
        with _ ->
            ()

        let! next = engine.AddAsync(torrent, saveDir)
        addTrackers next
        do! ensureStarted next
        return next
    }

    let private resolveMetadata
        (engine: ClientEngine)
        (manager: TorrentManager)
        (saveDir: string)
        (link: MagnetLink)
        (ct: CancellationToken)
        =
        task {
            if manager.HasMetadata then
                return manager
            else
                use raceCts = CancellationTokenSource.CreateLinkedTokenSource ct
                let httpTask = MagnetMetadata.tryFetch link raceCts.Token
                let waitTask = manager.WaitForMetadataAsync raceCts.Token
                let! finished = Task.WhenAny(httpTask, waitTask)

                if manager.HasMetadata then
                    raceCts.Cancel()
                    return manager
                elif obj.ReferenceEquals(finished, httpTask) then
                    match httpTask.Result with
                    | Some torrent ->
                        raceCts.Cancel()

                        try
                            do! waitTask
                        with _ ->
                            ()

                        return! swapInTorrent engine manager torrent saveDir
                    | None ->
                        do! waitTask
                        return manager
                else
                    raceCts.Cancel()
                    return manager
        }

    let start (engine: ClientEngine) (ctx: SessionContext) : Task =
        task {
            let url = ctx.Info.Url

            let saveDir =
                let dir = Path.GetDirectoryName ctx.Info.SavePath

                if String.IsNullOrEmpty dir then
                    ctx.Settings.SaveDirectory
                else
                    dir

            Directory.CreateDirectory saveDir |> ignore
            applyMagnetHint url ctx

            // Refresh the public tracker list cache (24h TTL). When the cache
            // is fresh this returns immediately; otherwise it fetches from
            // GitHub with an 8s timeout. A cold swarm needs every tracker it
            // can get, so wait for the list before adding the torrent.
            let cacheDir = EngineSettings.appDataDirectory ()
            let! runtimeTrackers = TrackerList.tryLoad ctx.Http cacheDir ctx.Ct

            let existing =
                engine.Torrents
                |> Seq.tryFind (fun m -> sameTorrent m url)

            let! added =
                match existing with
                | Some m -> Task.FromResult m
                | None ->
                    task {
                        if url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) then
                            let link = Trackers.sanitizeMagnetWith runtimeTrackers (MagnetLink.Parse url)
                            return! engine.AddAsync(link, saveDir)
                        elif
                            url.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                            || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                        then
                            let! bytes = ctx.Http.GetByteArrayAsync(url, ctx.Ct)
                            use ms = new MemoryStream(bytes)
                            let torrent = Torrent.Load ms
                            return! engine.AddAsync(torrent, saveDir)
                        else
                            let torrent = Torrent.Load url
                            return! engine.AddAsync(torrent, saveDir)
                    }

            let mutable manager = added
            addTrackers manager

            let mutable accounted = manager.Monitor.DataBytesReceived
            let account () =
                let received = manager.Monitor.DataBytesReceived
                ctx.Limiter.AccountBytes(max 0L (received - accounted))
                accounted <- received

            let download () = task {
                do! ensureStarted manager

                try
                    warmupCts.Cancel()
                with _ ->
                    ()

                if not manager.HasMetadata && url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) then
                    let link = Trackers.sanitizeMagnet (MagnetLink.Parse url)
                    let! resolved = resolveMetadata engine manager saveDir link ctx.Ct
                    if not (obj.ReferenceEquals(manager, resolved)) then accounted <- 0L
                    manager <- resolved

                if ctx.FileNameOverride.IsSome && manager.HasMetadata then
                    let root = manager.ContainingDirectory
                    for file in manager.Files do
                        let target =
                            if manager.Files.Count = 1 then ctx.Info.SavePath
                            else Path.Combine(ctx.Info.SavePath, Path.GetRelativePath(root, file.FullPath))
                        if not (String.Equals(file.FullPath, target, StringComparison.OrdinalIgnoreCase)) then
                            Directory.CreateDirectory(Path.GetDirectoryName target) |> ignore
                            do! manager.MoveFileAsync(file, target)
                applyPaths manager ctx

                if not (String.IsNullOrWhiteSpace manager.Name) && manager.Name <> "metadata" then
                    ctx.Sink.SetFileName (displayName manager ctx)

                let mutable retriedIo = false

                while not ctx.Ct.IsCancellationRequested && not manager.Complete do
                    account ()
                    report manager ctx

                    match manager.State with
                    | TorrentState.Error when not retriedIo ->
                        retriedIo <- true
                        let detail = formatError manager
                        ctx.Sink.SetFileName $"磁盘错误，正在重试… {detail}"
                        do! Task.Delay(1500, ctx.Ct)
                        do! ensureStarted manager
                    | TorrentState.Error ->
                        failwith (formatError manager)
                    | TorrentState.Stopped when not ctx.Ct.IsCancellationRequested ->
                        failwith "种子已停止"
                    | _ -> ()

                    do! Task.Delay(500, ctx.Ct)

                account ()
                if manager.Complete && not (isNull manager.Torrent) then
                    applyPaths manager ctx
                    ctx.Sink.SetDownloaded manager.Torrent.Size
                    ctx.Sink.SetRate 0L
                else
                    ctx.Ct.ThrowIfCancellationRequested()
            }

            let! outcome = task {
                try
                    do! download ()
                    return Ok ()
                with ex ->
                    return Result.Error ex
            }

            // PauseAsync is a no-op in MetadataMode. Wait for StopAsync before
            // releasing the scheduler slot or allowing the same torrent to resume.
            if ctx.Ct.IsCancellationRequested then
                try
                    do! manager.StopAsync(TimeSpan.FromSeconds 2.0)
                with _ ->
                    ()

            account ()
            match outcome with
            | Ok () -> ()
            | Result.Error ex -> Runtime.ExceptionServices.ExceptionDispatchInfo.Throw ex
        }
        :> Task
