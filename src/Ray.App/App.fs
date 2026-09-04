namespace Ray.App

open System
open System.Net
open System.Net.Http
open Avalonia
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.FuncUI.Hosts
open Avalonia.FuncUI.Elmish
open Avalonia.Themes.Fluent
open global.Elmish
open Ray.Core
open Ray.Engine
open Ray.Http
open Ray.Hls
open Ray.Torrent

type MainWindow(manager: DownloadManager) as this =
    inherit HostWindow()

    do
        base.Title <- "Ray"
        base.Width <- 960.0
        base.Height <- 640.0
        base.MinWidth <- 720.0
        base.MinHeight <- 400.0

        Program.mkProgram (Main.init manager) (Main.update manager) Main.view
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
        http.DefaultRequestHeaders.UserAgent.ParseAdd "Ray/0.1"

    let appData = EngineSettings.appDataDirectory ()
    let settings = { EngineSettings.defaults with SaveDirectory = EngineSettings.defaultSaveDirectory () }
    let store = new TaskStore(IO.Path.Combine(appData, "ray.db"))
    let manager = new DownloadManager(settings, store, http)
    let torrentEngine = TorrentDownload.createEngine (IO.Path.Combine(appData, "torrent-cache"))

    do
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
            desktop.MainWindow <- MainWindow manager

            desktop.ShutdownRequested.Add(fun _ ->
                (manager :> IDisposable).Dispose()
                torrentEngine.Dispose()
                http.Dispose())
        | _ -> ()

        base.OnFrameworkInitializationCompleted()
