namespace Ray.App

open System
open System.IO
open System.Reflection
open Avalonia
open Avalonia.Controls
open Avalonia.FuncUI
open Avalonia.FuncUI.DSL
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Threading
open global.Elmish
open Ray.Core
open Ray.Engine

module Main =
    type TaskFilter =
        | All
        | Active
        | Done

    type Services =
        { Manager: DownloadManager
          PickFolder: unit -> Threading.Tasks.Task<string option>
          PickTorrents: unit -> Threading.Tasks.Task<string list>
          ReadClipboard: unit -> Threading.Tasks.Task<string option>
          OpenPath: string -> unit
          RevealPath: string -> unit
          CopyText: string -> unit
          SaveSettings: EngineSettings -> unit }

    type Model =
        { Url: string
          SaveDir: string
          Tasks: TaskInfo list
          Status: string option
          Filter: TaskFilter
          ShowSettings: bool
          ConnText: string
          ConcurrentText: string
          LimitText: string
          PendingRemove: TaskId option
          StatusError: bool }

    type Msg =
        | SetUrl of string
        | SetSaveDir of string
        | Add
        | Pause of TaskId
        | Resume of TaskId
        | AskRemove of TaskId
        | ConfirmRemove of TaskId * bool
        | CancelRemove
        | EngineEvent of EngineEvent
        | ClearStatus
        | SetStatus of string
        | SetFilter of TaskFilter
        | ToggleSettings
        | SetConnText of string
        | SetConcurrentText of string
        | SetLimitText of string
        | ApplySettings
        | PickFolder
        | FolderPicked of string option
        | PickTorrent
        | TorrentsPicked of string list
        | Paste
        | ClipboardText of string option
        | OpenItem of TaskInfo
        | RevealItem of TaskInfo
        | CopyUrl of string
        | PauseAll
        | ResumeAll
        | ClearCompleted

    let version =
        match Assembly.GetExecutingAssembly().GetName().Version with
        | null -> "1.0.0"
        | v -> $"{v.Major}.{v.Minor}.{v.Build}"

    let private limitText (settings: EngineSettings) =
        match settings.SpeedLimitBytesPerSecond with
        | Some n when n > 0L -> string (n / 1024L)
        | _ -> ""

    let private flash (text: string) : Model * Cmd<Msg> -> Model * Cmd<Msg> =
        fun (model, cmd) ->
            if text = "" then
                { model with Status = None; StatusError = false }, cmd
            else
                { model with Status = Some text; StatusError = false },
                Cmd.batch [
                    cmd
                    Cmd.OfAsync.perform (fun () -> async { do! Async.Sleep 5000 }) () (fun _ -> ClearStatus)
                ]

    let private addUrls (manager: DownloadManager) (saveDir: string) (text: string) =
        let urls = Links.sources text

        if urls.Length = 0 then
            Error "请粘贴下载链接或选择种子文件"
        else
            Directory.CreateDirectory saveDir |> ignore
            let mutable added = 0
            let errors = ResizeArray<string>()

            for url in urls do
                try
                    manager.Add(url, saveDir) |> ignore
                    added <- added + 1
                with ex ->
                    errors.Add ex.Message

            if added = 0 then
                Error(String.Join("；", errors))
            elif errors.Count = 0 then
                Ok(if added = 1 then "" else $"已添加 {added} 个任务")
            else
                Ok $"已添加 {added} 个，失败 {errors.Count} 个"

    let init (services: Services) () : Model * Cmd<Msg> =
        let settings = services.Manager.Settings
        let tasks = services.Manager.Snapshot()
        let paused = tasks |> List.filter (fun t -> t.State = Paused) |> List.length

        { Model.Url = ""
          SaveDir = settings.SaveDirectory
          Tasks = tasks
          Status =
            if paused > 0 then
                Some $"已恢复 {tasks.Length} 个任务，上次未完成的已暂停"
            else
                None
          Filter = All
          ShowSettings = false
          ConnText = string settings.ConnectionsPerTask
          ConcurrentText = string settings.MaxConcurrentTasks
          LimitText = limitText settings
          PendingRemove = None
          StatusError = false },
        Cmd.none

    let update (services: Services) (msg: Msg) (model: Model) : Model * Cmd<Msg> =
        let manager = services.Manager

        let persistDir dir =
            manager.UpdateSettings { manager.Settings with SaveDirectory = dir }
            services.SaveSettings manager.Settings

        match msg with
        | SetUrl s -> { model with Url = s }, Cmd.none
        | SetSaveDir s -> { model with SaveDir = s }, Cmd.none
        | Add ->
            persistDir model.SaveDir
            match addUrls manager model.SaveDir model.Url with
            | Error e -> { model with Status = Some e; StatusError = true }, Cmd.none
            | Ok note -> flash note ({ model with Url = ""; Status = None; StatusError = false }, Cmd.none)
        | Pause id ->
            manager.Pause id
            model, Cmd.none
        | Resume id ->
            manager.Resume id
            model, Cmd.none
        | AskRemove id -> { model with PendingRemove = Some id }, Cmd.none
        | CancelRemove -> { model with PendingRemove = None }, Cmd.none
        | ConfirmRemove(id, deleteFile) ->
            manager.Remove(id, deleteFile)
            { model with
                Tasks = model.Tasks |> List.filter (fun t -> t.Id <> id)
                PendingRemove = None },
            Cmd.none
        | EngineEvent evt ->
            let tasks =
                match evt with
                | TaskAdded info ->
                    if model.Tasks |> List.exists (fun t -> t.Id = info.Id) then
                        model.Tasks |> List.map (fun t -> if t.Id = info.Id then info else t)
                    else
                        model.Tasks @ [ info ]
                | TaskUpdated info ->
                    model.Tasks
                    |> List.map (fun t -> if t.Id = info.Id then info else t)
                | TaskRemoved id -> model.Tasks |> List.filter (fun t -> t.Id <> id)

            { model with Tasks = tasks }, Cmd.none
        | ClearStatus -> { model with Status = None; StatusError = false }, Cmd.none
        | SetStatus s -> { model with Status = Some s; StatusError = true }, Cmd.none
        | SetFilter f -> { model with Filter = f }, Cmd.none
        | ToggleSettings -> { model with ShowSettings = not model.ShowSettings }, Cmd.none
        | SetConnText s -> { model with ConnText = s }, Cmd.none
        | SetConcurrentText s -> { model with ConcurrentText = s }, Cmd.none
        | SetLimitText s -> { model with LimitText = s }, Cmd.none
        | ApplySettings ->
            let conn =
                match Int32.TryParse(model.ConnText.Trim()) with
                | true, n -> n
                | _ -> manager.Settings.ConnectionsPerTask

            let concurrent =
                match Int32.TryParse(model.ConcurrentText.Trim()) with
                | true, n -> n
                | _ -> manager.Settings.MaxConcurrentTasks

            let limit =
                match Int64.TryParse(model.LimitText.Trim()) with
                | true, n when n > 0L -> Some(n * 1024L)
                | _ -> None

            let next =
                { manager.Settings with
                    SaveDirectory = model.SaveDir
                    ConnectionsPerTask = conn
                    MaxConcurrentTasks = concurrent
                    SpeedLimitBytesPerSecond = limit }
                |> EngineSettings.clamp

            manager.UpdateSettings next
            services.SaveSettings next

            flash
                "设置已保存"
                ({ model with
                    ConnText = string next.ConnectionsPerTask
                    ConcurrentText = string next.MaxConcurrentTasks
                    LimitText = limitText next
                    ShowSettings = false },
                 Cmd.none)
        | PickFolder ->
            model, Cmd.OfTask.perform services.PickFolder () FolderPicked
        | FolderPicked path ->
            match path with
            | Some dir when dir <> "" ->
                persistDir dir
                { model with SaveDir = dir }, Cmd.none
            | _ -> model, Cmd.none
        | PickTorrent ->
            model, Cmd.OfTask.perform services.PickTorrents () TorrentsPicked
        | TorrentsPicked paths ->
            if paths.IsEmpty then
                model, Cmd.none
            else
                persistDir model.SaveDir
                match addUrls manager model.SaveDir (String.Join("\n", paths)) with
                | Error e -> { model with Status = Some e; StatusError = true }, Cmd.none
                | Ok note -> flash note (model, Cmd.none)
        | Paste -> model, Cmd.OfTask.perform services.ReadClipboard () ClipboardText
        | ClipboardText text ->
            match text with
            | None
            | Some "" -> { model with Status = Some "剪贴板是空的"; StatusError = true }, Cmd.none
            | Some raw ->
                let parsed = Links.parse raw

                if parsed.Length > 1 then
                    persistDir model.SaveDir
                    match addUrls manager model.SaveDir raw with
                    | Error e -> { model with Status = Some e; StatusError = true }, Cmd.none
                    | Ok note -> flash note ({ model with Url = "" }, Cmd.none)
                else
                    { model with Url = raw.Trim(); Status = None; StatusError = false }, Cmd.none
        | OpenItem info ->
            if File.Exists info.SavePath || Directory.Exists info.SavePath then
                services.OpenPath info.SavePath
            else
                services.RevealPath info.SavePath

            model, Cmd.none
        | RevealItem info ->
            services.RevealPath info.SavePath
            model, Cmd.none
        | CopyUrl url ->
            services.CopyText url
            flash "已复制链接" (model, Cmd.none)
        | PauseAll ->
            manager.PauseAll()
            model, Cmd.none
        | ResumeAll ->
            manager.ResumeAll()
            model, Cmd.none
        | ClearCompleted ->
            manager.ClearCompleted()
            { model with
                Tasks = model.Tasks |> List.filter (fun t -> t.State <> Completed) },
            Cmd.none

    let subscribe (manager: DownloadManager) (_model: Model) : Sub<Msg> =
        let start (dispatch: Dispatch<Msg>) =
            manager.Events.Subscribe(fun evt ->
                Dispatcher.UIThread.Post(fun () -> dispatch (EngineEvent evt)))

        [ [ "engine" ], start ]

    let private muted = Color.Parse "#8b8d97"
    let private accent = Color.Parse "#4c8bf5"
    let private surface = Color.Parse "#25262b"
    let private bg = Color.Parse "#1a1b1e"
    let private chip = Color.Parse "#2c2e33"
    let private danger = Color.Parse "#e03131"

    let private actionButton (label: string) msg dispatch =
        Button.create [
            Button.content label
            Button.padding (Thickness(10.0, 4.0))
            Button.onClick (fun _ -> dispatch msg)
        ]

    let private ghostButton (label: string) msg dispatch =
        Button.create [
            Button.content label
            Button.padding (Thickness(10.0, 4.0))
            Button.background (SolidColorBrush chip)
            Button.onClick (fun _ -> dispatch msg)
        ]

    let private filterChip (label: string) (filter: TaskFilter) (model: Model) dispatch =
        let on = model.Filter = filter

        Button.create [
            Button.content label
            Button.padding (Thickness(12.0, 4.0))
            Button.background (SolidColorBrush(if on then accent else chip))
            Button.foreground (SolidColorBrush(if on then Color.Parse "#ffffff" else muted))
            Button.onClick (fun _ -> dispatch (SetFilter filter))
        ]

    let private settingRow (label: string) (value: string) (setMsg: string -> Msg) dispatch hint =
        DockPanel.create [
            DockPanel.children [
                TextBlock.create [
                    DockPanel.dock Dock.Left
                    TextBlock.text label
                    TextBlock.width 108.0
                    TextBlock.verticalAlignment VerticalAlignment.Center
                    TextBlock.foreground (SolidColorBrush muted)
                ]
                TextBlock.create [
                    DockPanel.dock Dock.Right
                    TextBlock.text hint
                    TextBlock.margin (Thickness(8.0, 0.0, 0.0, 0.0))
                    TextBlock.verticalAlignment VerticalAlignment.Center
                    TextBlock.foreground (SolidColorBrush muted)
                    TextBlock.fontSize 12.0
                ]
                TextBox.create [
                    TextBox.text value
                    TextBox.onTextChanged (setMsg >> dispatch)
                ]
            ]
        ]

    let private canOpen (info: TaskInfo) =
        info.State = Completed
        || File.Exists info.SavePath
        || Directory.Exists info.SavePath

    let private taskRow model dispatch (info: TaskInfo) =
        let pct = Progress.percent info.Progress

        let sizeText =
            match info.Progress.Total with
            | Some total -> $"{Format.bytes info.Progress.Downloaded} / {Format.bytes total}"
            | None -> Format.bytes info.Progress.Downloaded

        let speedText =
            match info.State with
            | Running -> Format.speed info.Progress.BytesPerSecond
            | other -> Format.state other

        let eta = if info.State = Running then Format.eta info.Progress else ""
        let error = defaultArg info.Error ""
        let confirming = model.PendingRemove = Some info.Id

        Border.create [
            Border.background (SolidColorBrush surface)
            Border.cornerRadius 8.0
            Border.padding 12.0
            Border.margin (Thickness(0.0, 0.0, 0.0, 8.0))
            Border.child (
                DockPanel.create [
                    DockPanel.lastChildFill true
                    DockPanel.children [
                        StackPanel.create [
                            DockPanel.dock Dock.Right
                            StackPanel.orientation Orientation.Horizontal
                            StackPanel.spacing 6.0
                            StackPanel.verticalAlignment VerticalAlignment.Center
                            StackPanel.children [
                                if confirming then
                                    actionButton "仅列表" (ConfirmRemove(info.Id, false)) dispatch
                                    Button.create [
                                        Button.content "含文件"
                                        Button.padding (Thickness(10.0, 4.0))
                                        Button.background (SolidColorBrush danger)
                                        Button.onClick (fun _ -> dispatch (ConfirmRemove(info.Id, true)))
                                    ]
                                    ghostButton "取消" CancelRemove dispatch
                                else
                                    match info.State with
                                    | Running -> actionButton "暂停" (Pause info.Id) dispatch
                                    | Queued
                                    | Paused
                                    | Failed -> actionButton "继续" (Resume info.Id) dispatch
                                    | _ -> ()

                                    if canOpen info then
                                        actionButton "打开" (OpenItem info) dispatch

                                    ghostButton "文件夹" (RevealItem info) dispatch
                                    ghostButton "删除" (AskRemove info.Id) dispatch
                            ]
                        ]
                        StackPanel.create [
                            StackPanel.spacing 4.0
                            StackPanel.children [
                                DockPanel.create [
                                    DockPanel.children [
                                        Border.create [
                                            DockPanel.dock Dock.Left
                                            Border.background (SolidColorBrush chip)
                                            Border.cornerRadius 4.0
                                            Border.padding (Thickness(6.0, 1.0))
                                            Border.margin (Thickness(0.0, 0.0, 8.0, 0.0))
                                            Border.verticalAlignment VerticalAlignment.Center
                                            Border.child (
                                                TextBlock.create [
                                                    TextBlock.text (Format.protocol info.Protocol)
                                                    TextBlock.fontSize 10.0
                                                    TextBlock.foreground (SolidColorBrush muted)
                                                ]
                                            )
                                        ]
                                        TextBlock.create [
                                            DockPanel.dock Dock.Right
                                            TextBlock.text $"%.0f{pct}%%"
                                            TextBlock.foreground (SolidColorBrush accent)
                                            TextBlock.margin (Thickness(8.0, 0.0, 0.0, 0.0))
                                        ]
                                        TextBlock.create [
                                            TextBlock.text info.FileName
                                            TextBlock.fontWeight FontWeight.SemiBold
                                            TextBlock.textTrimming TextTrimming.CharacterEllipsis
                                        ]
                                    ]
                                ]
                                ProgressBar.create [
                                    ProgressBar.minimum 0.0
                                    ProgressBar.maximum 100.0
                                    ProgressBar.value pct
                                    ProgressBar.height 6.0
                                ]
                                TextBlock.create [
                                    TextBlock.text
                                        $"{sizeText}    {speedText}    {info.Progress.Connections} 连接    {eta}"
                                    TextBlock.foreground (SolidColorBrush muted)
                                    TextBlock.fontSize 12.0
                                ]
                                if error <> "" then
                                    TextBlock.create [
                                        TextBlock.text error
                                        TextBlock.foreground Brushes.IndianRed
                                        TextBlock.fontSize 12.0
                                        TextBlock.textWrapping TextWrapping.Wrap
                                    ]
                                TextBlock.create [
                                    TextBlock.text info.Url
                                    TextBlock.foreground (SolidColorBrush muted)
                                    TextBlock.fontSize 11.0
                                    TextBlock.textTrimming TextTrimming.CharacterEllipsis
                                    TextBlock.cursor (new Input.Cursor(Input.StandardCursorType.Hand))
                                    TextBlock.onTapped (fun _ -> dispatch (CopyUrl info.Url))
                                ]
                            ]
                        ]
                    ]
                ]
            )
        ]

    let view model dispatch =
        let active = model.Tasks |> List.filter (fun t -> t.State = Running)
        let queued = model.Tasks |> List.filter (fun t -> t.State = Queued)
        let globalSpeed = active |> List.sumBy (fun t -> t.Progress.BytesPerSecond)

        let visible =
            model.Tasks
            |> List.filter (fun t ->
                match model.Filter with
                | All -> true
                | Active -> t.State <> Completed && t.State <> Canceled
                | Done -> t.State = Completed)

        DockPanel.create [
            DockPanel.background (SolidColorBrush bg)
            DockPanel.lastChildFill true
            DockPanel.children [
                Border.create [
                    DockPanel.dock Dock.Top
                    Border.padding (Thickness(16.0, 16.0, 16.0, 8.0))
                    Border.child (
                        StackPanel.create [
                            StackPanel.spacing 8.0
                            StackPanel.children [
                                DockPanel.create [
                                    DockPanel.children [
                                        Button.create [
                                            DockPanel.dock Dock.Right
                                            Button.content (if model.ShowSettings then "关闭设置" else "设置")
                                            Button.padding (Thickness(12.0, 6.0))
                                            Button.onClick (fun _ -> dispatch ToggleSettings)
                                        ]
                                        StackPanel.create [
                                            StackPanel.orientation Orientation.Horizontal
                                            StackPanel.spacing 10.0
                                            StackPanel.children [
                                                TextBlock.create [
                                                    TextBlock.text "Ray"
                                                    TextBlock.fontSize 22.0
                                                    TextBlock.fontWeight FontWeight.Bold
                                                ]
                                                TextBlock.create [
                                                    TextBlock.text $"下载器  {version}"
                                                    TextBlock.foreground (SolidColorBrush muted)
                                                    TextBlock.verticalAlignment VerticalAlignment.Center
                                                ]
                                            ]
                                        ]
                                    ]
                                ]
                                DockPanel.create [
                                    DockPanel.children [
                                        Button.create [
                                            DockPanel.dock Dock.Right
                                            Button.content "添加"
                                            Button.margin (Thickness(8.0, 0.0, 0.0, 0.0))
                                            Button.padding (Thickness(16.0, 8.0))
                                            Button.onClick (fun _ -> dispatch Add)
                                        ]
                                        Button.create [
                                            DockPanel.dock Dock.Right
                                            Button.content "种子"
                                            Button.margin (Thickness(8.0, 0.0, 0.0, 0.0))
                                            Button.padding (Thickness(16.0, 8.0))
                                            Button.onClick (fun _ -> dispatch PickTorrent)
                                        ]
                                        Button.create [
                                            DockPanel.dock Dock.Right
                                            Button.content "粘贴"
                                            Button.margin (Thickness(8.0, 0.0, 0.0, 0.0))
                                            Button.padding (Thickness(16.0, 8.0))
                                            Button.onClick (fun _ -> dispatch Paste)
                                        ]
                                        TextBox.create [
                                            TextBox.text model.Url
                                            TextBox.placeHolderText "粘贴 HTTP / m3u8 / magnet 链接，或拖入种子文件"
                                            TextBox.onTextChanged (SetUrl >> dispatch)
                                            TextBox.onKeyDown (fun e ->
                                                if e.Key = Input.Key.Enter then
                                                    e.Handled <- true
                                                    dispatch Add)
                                        ]
                                    ]
                                ]
                                DockPanel.create [
                                    DockPanel.children [
                                        Button.create [
                                            DockPanel.dock Dock.Right
                                            Button.content "浏览"
                                            Button.margin (Thickness(8.0, 0.0, 0.0, 0.0))
                                            Button.padding (Thickness(12.0, 6.0))
                                            Button.onClick (fun _ -> dispatch PickFolder)
                                        ]
                                        TextBlock.create [
                                            DockPanel.dock Dock.Left
                                            TextBlock.text "保存到"
                                            TextBlock.verticalAlignment VerticalAlignment.Center
                                            TextBlock.margin (Thickness(0.0, 0.0, 8.0, 0.0))
                                            TextBlock.foreground (SolidColorBrush muted)
                                        ]
                                        TextBox.create [
                                            TextBox.text model.SaveDir
                                            TextBox.onTextChanged (SetSaveDir >> dispatch)
                                        ]
                                    ]
                                ]
                                if model.ShowSettings then
                                    Border.create [
                                        Border.background (SolidColorBrush surface)
                                        Border.cornerRadius 8.0
                                        Border.padding 12.0
                                        Border.child (
                                            StackPanel.create [
                                                StackPanel.spacing 8.0
                                                StackPanel.children [
                                                    settingRow "同时下载" model.ConcurrentText SetConcurrentText dispatch "个任务"
                                                    settingRow "每任务连接" model.ConnText SetConnText dispatch "HTTP 分块数"
                                                    settingRow "速度上限" model.LimitText SetLimitText dispatch "KB/s，空为不限"
                                                    Button.create [
                                                        Button.content "保存设置"
                                                        Button.horizontalAlignment HorizontalAlignment.Left
                                                        Button.padding (Thickness(16.0, 6.0))
                                                        Button.onClick (fun _ -> dispatch ApplySettings)
                                                    ]
                                                ]
                                            ]
                                        )
                                    ]
                                match model.Status with
                                | Some s ->
                                    TextBlock.create [
                                        TextBlock.text s
                                        TextBlock.foreground (
                                            SolidColorBrush(if model.StatusError then danger else accent)
                                        )
                                        TextBlock.textWrapping TextWrapping.Wrap
                                    ]
                                | None -> ()
                                DockPanel.create [
                                    DockPanel.children [
                                        StackPanel.create [
                                            DockPanel.dock Dock.Right
                                            StackPanel.orientation Orientation.Horizontal
                                            StackPanel.spacing 6.0
                                            StackPanel.children [
                                                ghostButton "全部暂停" PauseAll dispatch
                                                ghostButton "全部继续" ResumeAll dispatch
                                                ghostButton "清除已完成" ClearCompleted dispatch
                                            ]
                                        ]
                                        StackPanel.create [
                                            StackPanel.orientation Orientation.Horizontal
                                            StackPanel.spacing 6.0
                                            StackPanel.children [
                                                filterChip "全部" All model dispatch
                                                filterChip "进行中" Active model dispatch
                                                filterChip "已完成" Done model dispatch
                                            ]
                                        ]
                                    ]
                                ]
                            ]
                        ]
                    )
                ]
                Border.create [
                    DockPanel.dock Dock.Bottom
                    Border.padding (Thickness(16.0, 8.0))
                    Border.child (
                        TextBlock.create [
                            TextBlock.text
                                $"下载中 {active.Length}    排队 {queued.Length}    共 {model.Tasks.Length}      总速度 {Format.speed globalSpeed}"
                            TextBlock.foreground (SolidColorBrush muted)
                            TextBlock.fontSize 12.0
                        ]
                    )
                ]
                ScrollViewer.create [
                    ScrollViewer.padding (Thickness(16.0, 8.0))
                    ScrollViewer.content (
                        StackPanel.create [
                            StackPanel.children [
                                if visible.IsEmpty then
                                    TextBlock.create [
                                        TextBlock.text (
                                            if model.Tasks.IsEmpty then
                                                "还没有任务。粘贴链接、选择种子，或把文件拖进来。"
                                            else
                                                "这个分组里没有任务。"
                                        )
                                        TextBlock.foreground (SolidColorBrush muted)
                                        TextBlock.margin (Thickness(0.0, 24.0, 0.0, 0.0))
                                    ]
                                else
                                    for t in List.rev visible do
                                        taskRow model dispatch t
                            ]
                        ]
                    )
                ]
            ]
        ]
