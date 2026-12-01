namespace Ray.App

open System
open System.Globalization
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

    type Panel =
        | Settings
        | Request
        | Queues

    type PlanInput =
        { Start: string
          Stop: string
          RepeatMinutes: string
          RedownloadCompleted: bool }

    type PlanField =
        | PlanStart
        | PlanStop
        | PlanInterval

    type RequestField =
        | Cookie
        | Referer
        | UserAgent
        | Authorization
        | SiteUsername
        | SitePassword
        | ProxyUrl
        | ProxyUsername
        | ProxyPassword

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
          OpenPanel: Panel option
          ConnText: string
          ConcurrentText: string
          LimitText: string
          PendingRemove: TaskId option
          StatusError: bool
          RequestContext: RequestContext
          Queues: DownloadQueue list
          SelectedQueue: Guid option
          QueueOrder: TaskId list
          QueueName: string
          PlanInput: PlanInput }

    type Msg =
        | SetUrl of string
        | SetSaveDir of string
        | Add of addOnly: bool
        | SetRequestField of RequestField * string
        | QueueChanged
        | SelectQueueIndex of int
        | SetQueueName of string
        | CreateQueue
        | ToggleQueue
        | StartWaitingTasks
        | MoveQueueTask of TaskId * int
        | SetPlanText of PlanField * string
        | SetPlanRedownload of bool
        | SavePlan
        | ClearPlan
        | Pause of TaskId
        | Resume of TaskId
        | AskRemove of TaskId
        | ConfirmRemove of TaskId * bool
        | CancelRemove
        | EngineEvent of EngineEvent
        | RefreshTasks
        | ClearStatus
        | SetStatus of string
        | SetFilter of TaskFilter
        | TogglePanel of Panel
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
        | OpenItem of string
        | RevealItem of string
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

    let private addUrls (manager: DownloadManager) (model: Model) addOnly context (text: string) =
        let urls = Links.sources text
        let protocolSupportsContext =
            urls.Length = 1
            && (RequestContext.tryHttpUri urls[0]).IsSome
            && ProtocolDetect.fromUrl urls[0] <> Torrent

        if urls.Length = 0 then
            Error "请粘贴下载链接或选择种子文件"
        elif context <> RequestContext.empty && not protocolSupportsContext then
            Error "请求参数只能用于单个 HTTP 或 HLS 链接"
        else
            let mutable added = 0
            let errors = ResizeArray<string>()

            for url in urls do
                try
                    manager.Add(url, model.SaveDir, ?queueId = model.SelectedQueue, addOnly = addOnly, requestContext = context)
                    |> ignore
                    added <- added + 1
                with
                | :? PlatformNotSupportedException ->
                    errors.Add "受保护的任务凭据需要 Windows"
                | _ ->
                    errors.Add "无法添加任务，请检查链接、队列和保存目录"

            if added = 0 then
                Error(String.Join("；", errors))
            elif errors.Count = 0 then
                Ok(if added = 1 then "" else $"已添加 {added} 个任务")
            else
                Ok $"已添加 {added} 个，失败 {errors.Count} 个"

    let private emptyPlan = { Start = ""; Stop = ""; RepeatMinutes = ""; RedownloadCompleted = false }

    let private planInput (plan: QueuePlan option) =
        let localTime (date: DateTimeOffset) = date.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
        match plan with
        | None -> emptyPlan
        | Some schedule ->
            { Start = localTime schedule.StartAt
              Stop = schedule.StopAt |> Option.map localTime |> Option.defaultValue ""
              RepeatMinutes = schedule.RepeatEvery |> Option.map (fun interval -> string (int interval.TotalMinutes)) |> Option.defaultValue ""
              RedownloadCompleted = schedule.RedownloadCompleted }

    let private parsePlan (input: PlanInput) =
        let parseLocal (value: string) =
            match DateTime.TryParseExact(value.Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None) with
            | true, date when not (TimeZoneInfo.Local.IsInvalidTime date || TimeZoneInfo.Local.IsAmbiguousTime date) ->
                Some(DateTimeOffset(date, TimeZoneInfo.Local.GetUtcOffset date))
            | _ -> None

        let stop =
            if String.IsNullOrWhiteSpace input.Stop then Ok None
            else
                match parseLocal input.Stop with
                | Some date -> Ok(Some date)
                | None -> Error "停止时间格式为 yyyy-MM-dd HH:mm，请填写有效且唯一的本地时间"

        let repeat =
            if String.IsNullOrWhiteSpace input.RepeatMinutes then Ok None
            else
                match Int32.TryParse(input.RepeatMinutes.Trim()) with
                | true, minutes when minutes > 0 -> Ok(Some(TimeSpan.FromMinutes(float minutes)))
                | _ -> Error "周期间隔应为正整数分钟"

        match parseLocal input.Start, stop, repeat with
        | Some start, Ok finish, Ok interval ->
            Ok { StartAt = start; StopAt = finish; RepeatEvery = interval; RedownloadCompleted = input.RedownloadCompleted }
        | None, _, _ -> Error "开始时间格式为 yyyy-MM-dd HH:mm，请填写有效且唯一的本地时间"
        | _, Error error, _
        | _, _, Error error -> Error error

    let private refreshQueues (manager: DownloadManager) (model: Model) =
        { model with
            Queues = manager.Queues()
            QueueOrder =
                model.SelectedQueue
                |> Option.map (fun id -> manager.QueueTasks(id) |> List.map (fun item -> item.Id))
                |> Option.defaultValue [] }

    let init (services: Services) () : Model * Cmd<Msg> =
        let settings = services.Manager.Settings
        let tasks = services.Manager.Snapshot()
        let paused = tasks |> List.filter (fun t -> t.State = Paused) |> List.length

        { Model.Url = ""
          SaveDir = settings.SaveDirectory
          Tasks = tasks
          Status = if paused > 0 then Some $"已恢复 {tasks.Length} 个任务，其中 {paused} 个已暂停" else None
          Filter = All
          OpenPanel = None
          ConnText = string settings.ConnectionsPerTask
          ConcurrentText = string settings.MaxConcurrentTasks
          LimitText = limitText settings
          PendingRemove = None
          StatusError = false
          RequestContext = RequestContext.empty
          Queues = services.Manager.Queues()
          SelectedQueue = None
          QueueOrder = []
          QueueName = ""
          PlanInput = emptyPlan },
        Cmd.none

    let update (services: Services) (msg: Msg) (model: Model) : Model * Cmd<Msg> =
        let manager = services.Manager

        let persistDir dir =
            manager.UpdateSettings { manager.Settings with SaveDirectory = dir }
            services.SaveSettings manager.Settings

        let userError text current = { current with Status = Some text; StatusError = true }, Cmd.none

        let addItems text addOnly context =
            match RequestContext.validate context with
            | Error message -> userError message model
            | Ok valid ->
                match addUrls manager model addOnly valid text with
                | Error message -> userError message model
                | Ok note ->
                    persistDir model.SaveDir
                    let status = if addOnly && note = "" then "任务已加入队列，等待启动" else note
                    flash status ({ model with Url = ""; RequestContext = RequestContext.empty }, Cmd.none)

        let queueAction action current =
            try
                action ()
                refreshQueues manager current, Cmd.none
            with
            | :? ArgumentException as ex -> userError ex.Message current
            | _ -> userError "无法更新队列，请检查计划和当前队列状态" current

        match msg with
        | SetUrl s -> { model with Url = s }, Cmd.none
        | SetSaveDir s -> { model with SaveDir = s }, Cmd.none
        | Add addOnly -> addItems model.Url addOnly model.RequestContext
        | SetRequestField(field, text) ->
            let context = model.RequestContext
            let next =
                match field with
                | Cookie -> { context with Cookie = text }
                | Referer -> { context with Referer = text }
                | UserAgent -> { context with UserAgent = text }
                | Authorization -> { context with Authorization = text }
                | SiteUsername -> { context with Username = text }
                | SitePassword -> { context with Password = text }
                | ProxyUrl -> { context with ProxyUrl = text }
                | ProxyUsername -> { context with ProxyUsername = text }
                | ProxyPassword -> { context with ProxyPassword = text }
            { model with RequestContext = next }, Cmd.none
        | QueueChanged -> refreshQueues manager model, Cmd.none
        | SelectQueueIndex index ->
            let choices = None :: (model.Queues |> List.map Some)
            match List.tryItem index choices with
            | Some choice when Option.map (fun queue -> queue.Id) choice <> model.SelectedQueue ->
                let selected = choice |> Option.map (fun queue -> queue.Id)
                let plan = choice |> Option.bind (fun queue -> queue.Plan)
                refreshQueues manager { model with SelectedQueue = selected; PlanInput = planInput plan }, Cmd.none
            | _ -> model, Cmd.none
        | SetQueueName name -> { model with QueueName = name }, Cmd.none
        | CreateQueue ->
            try
                let queue = manager.CreateQueue model.QueueName
                let next = { model with SelectedQueue = Some queue.Id; QueueName = ""; PlanInput = emptyPlan }
                refreshQueues manager next, Cmd.none
            with
            | :? ArgumentException as ex -> userError ex.Message model
            | _ -> userError "无法创建队列" model
        | ToggleQueue
        | StartWaitingTasks ->
            match model.Queues |> List.tryFind (fun queue -> Some queue.Id = model.SelectedQueue) with
            | Some queue ->
                let running = msg = StartWaitingTasks || not queue.IsRunning
                queueAction (fun () -> manager.SetQueueRunning(queue.Id, running)) model
            | None -> model, Cmd.none
        | MoveQueueTask(id, offset) -> queueAction (fun () -> manager.MoveInQueue(id, offset)) model
        | SetPlanText(field, text) ->
            let input = model.PlanInput
            let next =
                match field with
                | PlanStart -> { input with Start = text }
                | PlanStop -> { input with Stop = text }
                | PlanInterval -> { input with RepeatMinutes = text }
            { model with PlanInput = next }, Cmd.none
        | SetPlanRedownload selected ->
            { model with PlanInput = { model.PlanInput with RedownloadCompleted = selected } }, Cmd.none
        | SavePlan ->
            match model.SelectedQueue, parsePlan model.PlanInput with
            | Some id, Ok plan ->
                queueAction (fun () -> manager.SetQueuePlan(id, Some plan)) { model with Status = Some "队列计划已保存"; StatusError = false }
            | _, Error message -> userError message model
            | None, _ -> model, Cmd.none
        | ClearPlan ->
            match model.SelectedQueue with
            | Some id -> queueAction (fun () -> manager.SetQueuePlan(id, None)) { model with PlanInput = emptyPlan; Status = None }
            | None -> model, Cmd.none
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
        | RefreshTasks -> refreshQueues manager { model with Tasks = manager.Snapshot() }, Cmd.none
        | ClearStatus -> { model with Status = None; StatusError = false }, Cmd.none
        | SetStatus s -> { model with Status = Some s; StatusError = true }, Cmd.none
        | SetFilter f -> { model with Filter = f }, Cmd.none
        | TogglePanel panel ->
            { model with OpenPanel = if model.OpenPanel = Some panel then None else Some panel }, Cmd.none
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
                    OpenPanel = None },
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
                addItems (String.Join("\n", paths)) false RequestContext.empty
        | Paste -> model, Cmd.OfTask.perform services.ReadClipboard () ClipboardText
        | ClipboardText text ->
            match text with
            | None
            | Some "" -> { model with Status = Some "剪贴板是空的"; StatusError = true }, Cmd.none
            | Some raw ->
                if (Links.parse raw).Length > 1 && model.RequestContext = RequestContext.empty then
                    addItems raw false RequestContext.empty
                else
                    { model with Url = raw.Trim(); Status = None; StatusError = false }, Cmd.none
        | OpenItem path ->
            if File.Exists path || Directory.Exists path then
                services.OpenPath path
            else
                services.RevealPath path

            model, Cmd.none
        | RevealItem path ->
            services.RevealPath path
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
            let subscription =
                manager.Events.Subscribe(fun evt ->
                    Dispatcher.UIThread.Post(fun () -> dispatch (EngineEvent evt)))
            Dispatcher.UIThread.Post(fun () -> dispatch RefreshTasks)
            subscription

        let queue (dispatch: Dispatch<Msg>) =
            manager.QueueChanged.Subscribe(fun () ->
                Dispatcher.UIThread.Post(fun () -> dispatch QueueChanged))

        [ [ "engine" ], start; [ "queue" ], queue ]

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
            Button.onClick ((fun _ -> dispatch msg), SubPatchOptions.OnChangeOf (box msg))
        ]

    let private ghostButton (label: string) msg dispatch =
        Button.create [
            Button.content label
            Button.padding (Thickness(10.0, 4.0))
            Button.background (SolidColorBrush chip)
            Button.onClick ((fun _ -> dispatch msg), SubPatchOptions.OnChangeOf (box msg))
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

    let private requestPanel (context: RequestContext) dispatch =
        let field label value secret argument =
            StackPanel.create [
                StackPanel.width 222.0
                StackPanel.margin (Thickness(0.0, 0.0, 8.0, 6.0))
                StackPanel.children [
                    TextBlock.create [ TextBlock.text label; TextBlock.foreground (SolidColorBrush muted) ]
                    TextBox.create [
                        TextBox.text value
                        if secret then TextBox.passwordChar '●'
                        TextBox.onTextChanged (fun text -> dispatch (SetRequestField(argument, text)))
                    ]
                ]
            ]

        StackPanel.create [
            StackPanel.children [
                WrapPanel.create [
                    WrapPanel.children [
                        field "Cookie" context.Cookie true Cookie
                        field "Referer" context.Referer true Referer
                        field "User-Agent" context.UserAgent false UserAgent
                        field "Authorization" context.Authorization true Authorization
                        field "站点 Basic 用户名" context.Username false SiteUsername
                        field "站点 Basic 密码" context.Password true SitePassword
                        field "代理地址（HTTP/HTTPS）" context.ProxyUrl false ProxyUrl
                        field "代理用户名" context.ProxyUsername false ProxyUsername
                        field "代理密码" context.ProxyPassword true ProxyPassword
                    ]
                ]
                TextBlock.create [
                    TextBlock.text "参数应用于这一次添加的单个 HTTP/HLS 任务。Ray 使用 Windows 当前用户保护保存凭据。"
                    TextBlock.foreground (SolidColorBrush muted)
                    TextBlock.textWrapping TextWrapping.Wrap
                ]
            ]
        ]

    let private queuePanel (model: Model) dispatch =
        let input = model.PlanInput
        let planField width placeholder value field =
            TextBox.create [
                TextBox.width width
                TextBox.margin (Thickness(0.0, 0.0, 6.0, 6.0))
                TextBox.placeHolderText placeholder
                TextBox.text value
                TextBox.onTextChanged (fun text -> dispatch (SetPlanText(field, text)))
            ]

        let selected = model.Queues |> List.tryFind (fun queue -> Some queue.Id = model.SelectedQueue)
        StackPanel.create [
            StackPanel.spacing 6.0
            StackPanel.children [
                WrapPanel.create [
                    WrapPanel.children [
                        TextBox.create [
                            TextBox.width 190.0
                            TextBox.margin (Thickness(0.0, 0.0, 6.0, 0.0))
                            TextBox.placeHolderText "新队列的名称"
                            TextBox.text model.QueueName
                            TextBox.onTextChanged (SetQueueName >> dispatch)
                        ]
                        ghostButton "创建队列" CreateQueue dispatch
                        match selected with
                        | Some queue ->
                            ghostButton (if queue.IsRunning then "停止队列" else "启动队列") ToggleQueue dispatch
                            if queue.IsRunning then
                                ghostButton "启动等待任务" StartWaitingTasks dispatch
                        | None -> ()
                    ]
                ]
                match selected with
                | Some queue ->
                    WrapPanel.create [
                        WrapPanel.children [
                            planField 180.0 "开始 yyyy-MM-dd HH:mm" input.Start PlanStart
                            planField 180.0 "停止（可选）" input.Stop PlanStop
                            planField 140.0 "周期间隔（分钟）" input.RepeatMinutes PlanInterval
                            ghostButton "保存计划" SavePlan dispatch
                            if queue.Plan.IsSome then ghostButton "清除计划" ClearPlan dispatch
                        ]
                    ]
                    CheckBox.create [
                        CheckBox.content "每个周期重新下载已完成的 HTTP/HLS 任务"
                        CheckBox.isChecked input.RedownloadCompleted
                        CheckBox.onIsCheckedChanged (fun event ->
                            match event.Source with
                            | :? CheckBox as checkBox ->
                                dispatch (SetPlanRedownload(checkBox.IsChecked.GetValueOrDefault()))
                            | _ -> ())
                    ]
                    TextBlock.create [
                        TextBlock.text "计划使用本地时间，只在 Ray 打开时触发。重新下载时保留原文件。"
                        TextBlock.foreground (SolidColorBrush muted)
                        TextBlock.textWrapping TextWrapping.Wrap
                    ]
                | None ->
                    TextBlock.create [
                        TextBlock.text "选择队列后可调整任务顺序、启停队列和设置计划。"
                        TextBlock.foreground (SolidColorBrush muted)
                    ]
            ]
        ]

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
                                    if model.SelectedQueue.IsSome then
                                        ghostButton "上移" (MoveQueueTask(info.Id, -1)) dispatch
                                        ghostButton "下移" (MoveQueueTask(info.Id, 1)) dispatch

                                    match info.State with
                                    | Running -> actionButton "暂停" (Pause info.Id) dispatch
                                    | Queued
                                    | Paused
                                    | Failed -> actionButton "继续" (Resume info.Id) dispatch
                                    | _ -> ()

                                    if canOpen info then
                                        actionButton "打开" (OpenItem info.SavePath) dispatch

                                    ghostButton "文件夹" (RevealItem info.SavePath) dispatch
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
                                    let source =
                                        match RequestContext.tryHttpUri info.Url with
                                        | Some uri when uri.Query <> "" || uri.Fragment <> "" -> uri.GetLeftPart UriPartial.Path + "…"
                                        | _ -> info.Url
                                    TextBlock.text source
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
            (match model.SelectedQueue with
             | None -> List.rev model.Tasks
             | Some _ ->
                 let tasks = model.Tasks |> List.map (fun item -> item.Id, item) |> Map.ofList
                 model.QueueOrder |> List.choose (fun id -> Map.tryFind id tasks))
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
                                        StackPanel.create [
                                            DockPanel.dock Dock.Right
                                            StackPanel.orientation Orientation.Horizontal
                                            StackPanel.spacing 6.0
                                            StackPanel.children [
                                                ghostButton "队列管理" (TogglePanel Queues) dispatch
                                                ghostButton "请求参数" (TogglePanel Request) dispatch
                                                ghostButton "设置" (TogglePanel Settings) dispatch
                                            ]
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
                                            Button.onClick (fun _ -> dispatch (Add false))
                                        ]
                                        Button.create [
                                            DockPanel.dock Dock.Right
                                            Button.content "仅添加"
                                            Button.margin (Thickness(8.0, 0.0, 0.0, 0.0))
                                            Button.padding (Thickness(12.0, 8.0))
                                            Button.onClick (fun _ -> dispatch (Add true))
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
                                                    dispatch (Add false))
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
                                DockPanel.create [
                                    DockPanel.children [
                                        TextBlock.create [
                                            DockPanel.dock Dock.Left
                                            TextBlock.text "任务队列"
                                            TextBlock.verticalAlignment VerticalAlignment.Center
                                            TextBlock.margin (Thickness(0.0, 0.0, 8.0, 0.0))
                                            TextBlock.foreground (SolidColorBrush muted)
                                        ]
                                        let choices = None :: (model.Queues |> List.map (fun queue -> Some queue.Id))
                                        ComboBox.create [
                                            ComboBox.dataItems (
                                                "全部队列（添加到默认队列）" ::
                                                (model.Queues |> List.map (fun queue -> queue.Name + if queue.IsRunning then "（已启动）" else "（已停止）"))
                                            )
                                            ComboBox.selectedIndex (choices |> List.tryFindIndex ((=) model.SelectedQueue) |> Option.defaultValue 0)
                                            ComboBox.onSelectedIndexChanged (SelectQueueIndex >> dispatch)
                                        ]
                                    ]
                                ]
                                if model.OpenPanel = Some Queues then
                                    queuePanel model dispatch
                                if model.OpenPanel = Some Request then
                                    requestPanel model.RequestContext dispatch
                                if model.OpenPanel = Some Settings then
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
                                    for t in visible do
                                        taskRow model dispatch t |> View.withKey (TaskId.toString t.Id)
                            ]
                        ]
                    )
                ]
            ]
        ]
