namespace Ray.Torrent

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Threading.Tasks
open MonoTorrent
open MonoTorrent.Client
open Ray.Engine

module TorrentDownload =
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
                MaximumConnections = 200,
                MaximumHalfOpenConnections = 16,
                MaximumOpenFiles = 32
            )
                .ToSettings()

        new ClientEngine(settings)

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

        for tr in Trackers.missing Trackers.extra existing do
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
            elif not (String.IsNullOrWhiteSpace manager.ContainingDirectory) then
                ctx.Sink.SetSavePath manager.ContainingDirectory

    let private report (manager: TorrentManager) (ctx: SessionContext) =
        let name =
            if not (String.IsNullOrWhiteSpace manager.Name) && manager.Name <> "metadata" then
                manager.Name
            else
                match manager.State with
                | TorrentState.Metadata -> "正在获取磁力元数据…"
                | TorrentState.Hashing
                | TorrentState.HashingPaused -> "正在校验…"
                | TorrentState.Starting -> "正在启动…"
                | TorrentState.Error -> "出错"
                | _ -> ctx.Info.FileName

        ctx.Sink.SetFileName name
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
            ctx.Sink.SetFileName "正在连接 BitTorrent 网络…"

            let existing =
                engine.Torrents
                |> Seq.tryFind (fun m -> sameTorrent m url)

            let! (manager: TorrentManager) =
                match existing with
                | Some m -> Task.FromResult m
                | None ->
                    task {
                        if url.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) then
                            return! engine.AddAsync(Trackers.sanitizeMagnet (MagnetLink.Parse url), saveDir)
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

            addTrackers manager

            try
                do! ensureStarted manager

                if not manager.HasMetadata then
                    ctx.Sink.SetFileName "正在获取磁力元数据…"
                    do! manager.WaitForMetadataAsync(ctx.Ct)

                applyPaths manager ctx

                if not (String.IsNullOrWhiteSpace manager.Name) && manager.Name <> "metadata" then
                    ctx.Sink.SetFileName manager.Name

                let mutable retriedIo = false

                while not ctx.Ct.IsCancellationRequested && not manager.Complete do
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

                if manager.Complete && not (isNull manager.Torrent) then
                    applyPaths manager ctx
                    ctx.Sink.SetDownloaded manager.Torrent.Size
                    ctx.Sink.SetRate 0L
                else
                    ctx.Ct.ThrowIfCancellationRequested()
            finally
                // PauseAsync is a no-op in MetadataMode. Stop so delete/pause
                // actually ends a magnet still fetching metadata.
                if ctx.Ct.IsCancellationRequested then
                    try
                        manager.StopAsync(TimeSpan.FromSeconds 2.0) |> ignore
                    with _ ->
                        ()
        }
        :> Task
