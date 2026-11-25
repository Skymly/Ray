namespace Ray.App

open System
open System.Net
open System.Net.Http
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.FuncUI.Hosts
open Avalonia.FuncUI.Elmish
open Avalonia.Input
open Avalonia.Input.Platform
open Avalonia.Platform.Storage
open Avalonia.Themes.Fluent
open global.Elmish
open Ray.Core
open Ray.Engine
open Ray.Http
open Ray.Hls
open Ray.Torrent

type MainWindow(manager: DownloadManager, saveSettings: EngineSettings -> unit) as this =
    inherit HostWindow()

    let pickFolder () =
        task {
            let opts = FolderPickerOpenOptions(Title = "选择保存目录", AllowMultiple = false)
            let! folders = this.StorageProvider.OpenFolderPickerAsync(opts)

            if folders.Count = 0 then
                return None
            else
                return Option.ofObj (folders[0].TryGetLocalPath())
        }

    let pickTorrents () =
        task {
            let torrentType = FilePickerFileType("种子文件")
            torrentType.Patterns <- [| "*.torrent" |]

            let opts =
                FilePickerOpenOptions(
                    Title = "打开种子文件",
                    AllowMultiple = true,
                    FileTypeFilter = [| torrentType |]
                )

            let! files = this.StorageProvider.OpenFilePickerAsync(opts)

            return [
                for file in files do
                    match file.TryGetLocalPath() with
                    | null -> ()
                    | path -> path
            ]
        }

    let readClipboard () =
        task {
            match this.Clipboard with
            | null -> return None
            | cb ->
                let! text = ClipboardExtensions.TryGetTextAsync cb

                if String.IsNullOrWhiteSpace text then
                    return None
                else
                    return Some text
        }

    let copyText (text: string) =
        match this.Clipboard with
        | null -> ()
        | cb -> ClipboardExtensions.SetTextAsync(cb, text) |> ignore

    let tryAdd (url: string) =
        try
            manager.Add(url, manager.Settings.SaveDirectory) |> ignore
        with _ ->
            ()

    do
        base.Title <- "Ray"
        base.Width <- 980.0
        base.Height <- 680.0
        base.MinWidth <- 760.0
        base.MinHeight <- 440.0

        DragDrop.SetAllowDrop(this, true)

        this.AddHandler(
            DragDrop.DragOverEvent,
            EventHandler<DragEventArgs>(fun _ e ->
                e.DragEffects <- DragDropEffects.Copy
                e.Handled <- true)
        )

        this.AddHandler(
            DragDrop.DropEvent,
            EventHandler<DragEventArgs>(fun _ e ->
                match DataTransferExtensions.TryGetFiles e.DataTransfer with
                | null -> ()
                | files ->
                    for file in files do
                        match file.TryGetLocalPath() with
                        | null -> ()
                        | path when path.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) ->
                            tryAdd path
                        | _ -> ()

                match DataTransferExtensions.TryGetText e.DataTransfer with
                | null -> ()
                | text when String.IsNullOrWhiteSpace text -> ()
                | text ->
                    for url in Links.sources text do
                        tryAdd url

                e.Handled <- true)
        )

        let services: Main.Services =
            { Manager = manager
              PickFolder = pickFolder
              PickTorrents = pickTorrents
              ReadClipboard = readClipboard
              OpenPath = Shell.openPath
              RevealPath = Shell.reveal
              CopyText = copyText
              SaveSettings = saveSettings }

        Program.mkProgram (Main.init services) (Main.update services) Main.view
        |> Program.withHost this
        |> Program.withSubscription (Main.subscribe manager)
        |> Program.run

type App() =
    inherit Application()

    let httpHandler =
        new SocketsHttpHandler(
            EnableMultipleHttp2Connections = true,
            PooledConnectionLifetime = TimeSpan.FromMinutes 5.0,
            PooledConnectionIdleTimeout = TimeSpan.FromMinutes 2.0,
            MaxConnectionsPerServer = 32,
            AutomaticDecompression = DecompressionMethods.All
        )

    let http = new HttpClient(httpHandler, true)

    do
        http.Timeout <- Threading.Timeout.InfiniteTimeSpan
        http.DefaultRequestHeaders.UserAgent.ParseAdd "Ray/1.0"

    let appData = EngineSettings.appDataDirectory ()
    let settings = SettingsStore.load ()
    let store = new TaskStore(IO.Path.Combine(appData, "ray.db"))
    let manager = new DownloadManager(settings, store, http)
    let torrentEngine = TorrentDownload.createEngine (IO.Path.Combine(appData, "torrent-cache"))

    do
        IO.Directory.CreateDirectory settings.SaveDirectory |> ignore
        manager.Register(Http, HttpDownload.start)
        manager.Register(Hls, HlsDownload.start)
        manager.Register(Torrent, TorrentDownload.start torrentEngine)
        manager.LoadPersisted()

    override this.Initialize() =
        this.Styles.Add(FluentTheme())
        this.RequestedThemeVariant <- Styling.ThemeVariant.Dark

    override this.OnFrameworkInitializationCompleted() =
        match this.ApplicationLifetime with
        | :? IClassicDesktopStyleApplicationLifetime as desktop ->
            desktop.MainWindow <- MainWindow(manager, SettingsStore.save)

            desktop.ShutdownRequested.Add(fun _ ->
                SettingsStore.save manager.Settings
                (manager :> IDisposable).Dispose()
                torrentEngine.Dispose()
                http.Dispose())
        | _ -> ()

        base.OnFrameworkInitializationCompleted()
