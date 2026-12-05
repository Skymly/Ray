namespace Ray.App

open System
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.ApplicationLifetimes
open Avalonia.FuncUI.Hosts
open Avalonia.FuncUI.Elmish
open Avalonia.Input
open Avalonia.Input.Platform
open Avalonia.Platform.Storage
open Avalonia.Interactivity
open Avalonia.Styling
open Avalonia.VisualTree
open global.Elmish
open Ray.Core
open Ray.Engine
open Ray.Http
open Ray.Hls
open Ray.Torrent

type MainWindow(manager: DownloadManager, saveSettings: EngineSettings -> unit) as this =
    inherit HostWindow()

    let interaction = Event<Workspace.Msg>()
    let mutable hovering = false

    let showDropHint value =
        if hovering <> value then
            hovering <- value
            interaction.Trigger(Workspace.DragChanged value)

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

    let clipboard = ClipboardWatcher(this, manager.ReadPreference "clipboard.enabled" = Some "true", readClipboard)

    let copyText (text: string) =
        clipboard.Suppress text
        match this.Clipboard with
        | null -> ()
        | cb -> ClipboardExtensions.SetTextAsync(cb, text) |> ignore

    let tryAdd (url: string) =
        try
            manager.Add(url, "") |> ignore
        with _ ->
            ()

    let dropSources transfer =
        [ match DataTransferExtensions.TryGetFiles transfer with
          | null -> ()
          | files ->
              for file in files do
                  let path = file.TryGetLocalPath()
                  if not (isNull path) && path.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) then
                      yield path
          yield! Links.parse (DataTransferExtensions.TryGetText transfer) ]
        |> List.distinct

    let mutable exitPrompt: Window option = None

    let confirmExit (queue: DownloadQueue) =
        match exitPrompt with
        | Some prompt -> prompt.Activate()
        | None ->
            this.Show()
            this.WindowState <- WindowState.Normal
            this.Activate()
            let prompt = Window(Title = "Ray · 队列完成", Width = 390., SizeToContent = SizeToContent.Height,
                                CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterOwner)
            let panel = StackPanel(Margin = Thickness 16., Spacing = 10.)
            let message = TextBlock(TextWrapping = Media.TextWrapping.Wrap)
            let cancel = Button(Content = "取消退出")
            let mutable seconds = 10
            let display () = message.Text <- $"「{queue.Name}」已完成。Ray 将在 {seconds} 秒后退出。"
            let timer = Threading.DispatcherTimer(Interval = TimeSpan.FromSeconds 1.)
            cancel.Click.Add(fun _ -> prompt.Close())
            timer.Tick.Add(fun _ ->
                seconds <- seconds - 1
                display ()
                if seconds = 0 then
                    prompt.Close()
                    match Application.Current.ApplicationLifetime with
                    | :? IClassicDesktopStyleApplicationLifetime as desktop -> desktop.Shutdown()
                    | _ -> this.Close())
            prompt.Closed.Add(fun _ -> timer.Stop(); exitPrompt <- None)
            panel.Children.Add message
            panel.Children.Add cancel
            prompt.Content <- panel
            exitPrompt <- Some prompt
            display ()
            prompt.Show this
            timer.Start()

    let onCompletion (queue: DownloadQueue, path: string) =
        Threading.Dispatcher.UIThread.Post(fun () ->
            try
                match queue.Completion with
                | NoAction -> ()
                | PlaySound -> Shell.completionSound ()
                | OpenFolder -> Shell.openPath (if IO.Directory.Exists path then path else IO.Path.GetDirectoryName path)
                | RunCommand(exe, args) ->
                    use child = Diagnostics.Process.Start(Shell.commandStart exe args path)
                    ()
                | ExitRay -> confirmExit queue
            with _ -> interaction.Trigger(Workspace.SetStatus "队列完成动作执行失败，请检查程序或目录"))

    do
        let completion = manager.QueueCompleted.Subscribe onCompletion
        this.Closed.Add(fun _ -> completion.Dispose())
        base.Title <- "Ray"
        base.Width <- 1080.
        base.Height <- 740.
        base.MinWidth <- 840.
        base.MinHeight <- 520.
        base.ExtendClientAreaToDecorationsHint <- true
        base.ExtendClientAreaTitleBarHeightHint <- Theme.chromeHeight
        base.WindowDecorations <- WindowDecorations.Full
        base.WindowDecorationsTheme <- Application.Current.FindResource("RayWindowDecorations") :?> ControlTheme
        use icon = Platform.AssetLoader.Open(Uri("avares://Ray.App/Assets/ray.png"))
        base.Icon <- WindowIcon icon
        this.AddHandler(
            InputElement.KeyDownEvent,
            EventHandler<KeyEventArgs>(fun _ e ->
                if e.Key = Key.L && e.KeyModifiers = KeyModifiers.Control then
                    interaction.Trigger(Workspace.Navigate Workspace.TaskList)
                    Avalonia.Threading.Dispatcher.UIThread.Post((fun () ->
                        this.GetVisualDescendants()
                        |> Seq.tryPick (function :? TextBox as box when box.Name = "DownloadUrl" -> Some box | _ -> None)
                        |> Option.iter (fun box -> box.Focus() |> ignore; box.SelectAll())), Avalonia.Threading.DispatcherPriority.Background)
                    e.Handled <- true),
            RoutingStrategies.Tunnel)
        this.AddHandler(
            InputElement.KeyDownEvent,
            EventHandler<KeyEventArgs>(fun _ e ->
                if e.Key = Key.Escape then
                    interaction.Trigger Workspace.Dismiss
                    e.Handled <- true),
            RoutingStrategies.Bubble)

        DragDrop.SetAllowDrop(this, true)

        let setEffect (e: DragEventArgs) =
            e.DragEffects <- if hovering then DragDropEffects.Copy else DragDropEffects.None
            e.Handled <- true
        this.AddHandler(DragDrop.DragEnterEvent, EventHandler<DragEventArgs>(fun _ e ->
            showDropHint (dropSources e.DataTransfer |> List.isEmpty |> not)
            setEffect e), RoutingStrategies.Bubble, true)
        this.AddHandler(DragDrop.DragOverEvent, EventHandler<DragEventArgs>(fun _ e -> setEffect e), RoutingStrategies.Bubble, true)
        this.AddHandler(DragDrop.DragLeaveEvent, EventHandler<DragEventArgs>(fun _ _ -> showDropHint false), RoutingStrategies.Bubble, true)

        this.AddHandler(
            DragDrop.DropEvent,
            EventHandler<DragEventArgs>(fun _ e ->
                showDropHint false
                dropSources e.DataTransfer |> List.iter tryAdd
                e.Handled <- true), RoutingStrategies.Bubble, true
        )

        let services: Workspace.Services =
            { Manager = manager
              PickFolder = pickFolder
              PickTorrents = pickTorrents
              ReadClipboard = readClipboard
              OpenPath = Shell.openPath
              RevealPath = Shell.reveal
              CopyText = copyText
              ClipboardChanged = clipboard.Changed
              SetClipboardEnabled = clipboard.SetEnabled
              SaveSettings = saveSettings }

        let tools = new DownloadToolsView(manager)
        this.Closed.Add(fun _ -> (tools :> IDisposable).Dispose())
        Program.mkProgram (Workspace.init services) (Workspace.update services) (Main.view tools)
        |> Program.withHost this
        |> Program.withSubscription (fun model ->
            (["window"], fun dispatch -> interaction.Publish.Subscribe dispatch) :: Workspace.subscribe services model)
        |> Program.run

type App() =
    inherit Application()

    let http = RequestTransport.CreateClient()

    let appData = EngineSettings.appDataDirectory ()
    let settings = SettingsStore.load ()
    let store = new TaskStore(IO.Path.Combine(appData, "ray.db"))
    let torrentEngine = TorrentDownload.createEngine (IO.Path.Combine(appData, "torrent-cache"))
    let manager = new DownloadManager(settings, store, http, setTorrentRate = TorrentDownload.setDownloadRate torrentEngine)

    do
        IO.Directory.CreateDirectory settings.SaveDirectory |> ignore
        manager.Register(Http, HttpDownload.start)
        manager.Register(Ftp, Ray.Ftp.FtpDownload.start)
        manager.Register(Hls, HlsDownload.start)
        manager.Register(Torrent, TorrentDownload.start torrentEngine)

    override this.Initialize() =
        Theme.install this
        Theme.apply this (Theme.mode (manager.ReadPreference "theme"))

    override this.OnFrameworkInitializationCompleted() =
        match this.ApplicationLifetime with
        | :? IClassicDesktopStyleApplicationLifetime as desktop ->
            let window = MainWindow(manager, SettingsStore.save)
            desktop.MainWindow <- window
            let show () =
                window.Show()
                if window.WindowState = WindowState.Minimized then window.WindowState <- WindowState.Normal
                window.Activate()
            let wake = DesktopInstance.Listen(appData, fun () -> Threading.Dispatcher.UIThread.Post show)
            let menu = NativeMenu()
            let item label action =
                let entry = NativeMenuItem(Header = label)
                entry.Click.Add(fun _ -> action ())
                menu.Items.Add entry
            item "显示主窗口" show
            item "全部暂停" manager.PauseAll
            item "全部继续" manager.ResumeAll
            item "退出 Ray" (fun () -> desktop.Shutdown())
            use asset = Platform.AssetLoader.Open(Uri("avares://Ray.App/Assets/ray.png"))
            let tray = new TrayIcon(Icon = WindowIcon(asset), Menu = menu, ToolTipText = "Ray", IsVisible = true)
            tray.Clicked.Add(fun _ -> show ())
            let icons = TrayIcons()
            icons.Add tray
            TrayIcon.SetIcons(this, icons)
            let trayStatus = Threading.DispatcherTimer(Interval = TimeSpan.FromSeconds 1.)
            trayStatus.Tick.Add(fun _ ->
                let active = manager.Snapshot() |> List.filter (fun task -> task.State = Running)
                let speed = Format.speed (active |> List.sumBy _.Progress.BytesPerSecond)
                tray.ToolTipText <- $"Ray · {active.Length} 个活跃任务 · {speed}")
            trayStatus.Start()
            window.Closing.Add(fun e ->
                if e.CloseReason = WindowCloseReason.WindowClosing && manager.ReadPreference "tray.close" = Some "true" then
                    e.Cancel <- true
                    window.Hide())

            manager.LoadPersisted()

            let bridgeCancellation = new Threading.CancellationTokenSource()
            let bridge =
                Threading.Tasks.Task.Run(Func<Threading.Tasks.Task>(fun () ->
                    BrowserInbox.start appData manager http bridgeCancellation.Token))

            desktop.Exit.Add(fun _ ->
                wake.Dispose()
                trayStatus.Stop()
                tray.Dispose()
                bridgeCancellation.Cancel()
                try bridge.GetAwaiter().GetResult() with _ -> ()
                bridgeCancellation.Dispose()
                SettingsStore.save manager.Settings
                (manager :> IDisposable).Dispose()
                torrentEngine.Dispose()
                http.Dispose())
        | _ -> ()

        base.OnFrameworkInitializationCompleted()
