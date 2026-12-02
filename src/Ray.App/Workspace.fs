namespace Ray.App

open System
open System.Globalization
open System.IO
open System.Reflection
open Avalonia.Threading
open global.Elmish
open Ray.Core
open Ray.Engine

module Workspace =
    type TaskFilter =
        | All
        | Active
        | Done

    type Panel =
        | Settings
        | Request
        | RefreshSource of TaskId
        | Queues
        | Categories
        | Batch

    type Draft =
        { Url: string
          FileName: string
          Directory: string
          Sha256: string
          Category: string option }

    type DraftField = DraftName | DraftDirectory | DraftHash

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
          OpenTools: unit -> unit
          ClipboardChanged: IEvent<string>
          SetClipboardEnabled: bool -> unit
          SaveSettings: EngineSettings -> unit }

    type Model =
        { Url: string
          SaveDir: string
          FileName: string
          Drafts: Draft list
          BatchAddOnly: bool
          ThemeMode: string
          CloseToTray: bool
          ClipboardEnabled: bool
          QuotaLimitText: string
          QuotaPeriodText: string
          Quota: QuotaSnapshot
          Tasks: TaskInfo list
          Status: string option
          SortIndex: int
          Facet: string
          SpeedSamples: int64 list
          Search: string
          Dragging: bool
          CompactComposer: bool
          ToolsOpen: bool
          AppliedLimit: int64 option
          Filter: TaskFilter
          OpenPanel: Panel option
          ConnText: string
          ConcurrentText: string
          LimitText: string
          PendingRemove: TaskId option
          StatusError: bool
          RequestContext: RequestContext
          DetailTask: TaskId option
          DetailChunks: Chunks.Snapshot array
          DetailQueue: Guid
          DetailExpected: string
          DetailDigest: string
          DetailBusy: bool
          ScannerEnabled: bool
          ReplacementUrl: string
          ReplacementContext: RequestContext option
          ExpectedSha256: string
          Categories: FileCategory list
          Category: string option
          CategoryRulesText: string
          TaskCategories: Map<TaskId, string>
          ScanResults: Map<TaskId, ScanOutcome>
          Queues: DownloadQueue list
          SelectedQueue: Guid option
          QueueOrder: TaskId list
          ActionKind: int
          ActionProgram: string
          ActionArgs: string
          QueueName: string
          PlanInput: PlanInput }

    type Msg =
        | SetUrl of string
        | OpenTools
        | ClipboardObserved of string
        | SelectTheme of int
        | SetCloseToTray of bool
        | SetClipboardEnabled of bool
        | SetQuotaLimit of string
        | SetQuotaPeriod of string
        | SaveQuota
        | SetSaveDir of string
        | SetFileName of string
        | MakeDefaultDirectory
        | EditDraft of int * DraftField * string
        | SelectDraftCategory of int * int
        | ConfirmBatch
        | CancelBatch
        | SetExpectedSha256 of string
        | SelectCategory of int
        | SetCategoryRules of string
        | SaveCategories
        | Add of addOnly: bool
        | ToggleDetail of TaskId
        | SetDetailExpected of string
        | HashFile of TaskId
        | Rescan of TaskId
        | DetailResult of TaskId * Result<string option, string>
        | EditSource of TaskId
        | SetReplacementUrl of string
        | EditReplacementContext of bool
        | SetReplacementField of RequestField * string
        | SaveReplacement of TaskId
        | SetRequestField of RequestField * string
        | QueueChanged
        | SelectQueueIndex of int
        | SetQueueName of string
        | CreateQueue
        | RenameQueue
        | DeleteQueue
        | MoveToQueue of TaskId * int
        | ChooseAction of int
        | SetActionProgram of string
        | SetActionArgs of string
        | SaveAction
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
        | SetSort of int
        | SelectFacet of string
        | SampleSpeed
        | ShowSettings
        | SetSearch of string
        | DragChanged of bool
        | SetCompactComposer of bool
        | ToolsClosed
        | Dismiss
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
            && ((RequestContext.tryHttpUri urls[0]).IsSome || ProtocolDetect.fromUrl urls[0] = Ftp)
            && ProtocolDetect.fromUrl urls[0] <> Torrent

        if urls.Length = 0 then
            Error "请粘贴下载链接或选择种子文件"
        elif context <> RequestContext.empty && not protocolSupportsContext then
            Error "请求参数只能用于单个 HTTP、HLS 或 FTP 链接"
        else
            let mutable added = 0
            let errors = ResizeArray<string>()

            for url in urls do
                try
                    manager.Add(url, model.SaveDir, ?queueId = model.SelectedQueue, addOnly = addOnly, requestContext = context,
                                expectedSha256 = model.ExpectedSha256, ?category = model.Category, fileName = model.FileName)
                    |> ignore
                    added <- added + 1
                with
                | :? ArgumentException as ex -> errors.Add ex.Message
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
            Quota = manager.Quota
            QueueOrder =
                model.SelectedQueue
                |> Option.map (fun id -> manager.QueueTasks(id) |> List.map (fun item -> item.Id))
                |> Option.defaultValue [] }

    let init (services: Services) () : Model * Cmd<Msg> =
        let settings = services.Manager.Settings
        let tasks = services.Manager.Snapshot()
        let paused = tasks |> List.filter (fun t -> t.State = Paused) |> List.length

        { Model.Url = ""
          SaveDir = ""
          FileName = ""
          Drafts = []
          BatchAddOnly = false
          ThemeMode = Theme.mode (services.Manager.ReadPreference "theme")
          CloseToTray = services.Manager.ReadPreference "tray.close" = Some "true"
          ClipboardEnabled = services.Manager.ReadPreference "clipboard.enabled" = Some "true"
          QuotaLimitText = if services.Manager.Quota.LimitBytes > 0L then (decimal services.Manager.Quota.LimitBytes / 1048576M).ToString(CultureInfo.InvariantCulture) else ""
          QuotaPeriodText = (decimal services.Manager.Quota.PeriodSeconds / 60M).ToString(CultureInfo.InvariantCulture)
          Quota = services.Manager.Quota
          Tasks = tasks
          Status = if paused > 0 then Some $"已恢复 {tasks.Length} 个任务，其中 {paused} 个已暂停" else None
          SortIndex = 0
          Facet = ""
          SpeedSamples = []
          Search = ""
          Dragging = false
          CompactComposer = false
          ToolsOpen = false
          AppliedLimit = settings.SpeedLimitBytesPerSecond
          Filter = All
          OpenPanel = None
          ConnText = string settings.ConnectionsPerTask
          ConcurrentText = string settings.MaxConcurrentTasks
          LimitText = limitText settings
          PendingRemove = None
          StatusError = false
          RequestContext = RequestContext.empty
          DetailTask = None
          DetailChunks = [||]
          DetailQueue = Guid.Empty
          DetailExpected = ""
          DetailDigest = ""
          DetailBusy = false
          ScannerEnabled = false
          ReplacementUrl = ""
          ReplacementContext = None
          ExpectedSha256 = ""
          Categories = services.Manager.Categories()
          Category = None
          CategoryRulesText = Classification.format (services.Manager.Categories())
          TaskCategories = tasks |> List.choose (fun info -> services.Manager.CategoryOf info.Id |> Option.map (fun name -> info.Id, name)) |> Map.ofList
          ScanResults = tasks |> List.choose (fun info -> services.Manager.ScanOf info.Id |> Option.map (fun result -> info.Id, result)) |> Map.ofList
          Queues = services.Manager.Queues()
          SelectedQueue = None
          QueueOrder = []
          ActionKind = 0
          ActionProgram = ""
          ActionArgs = ""
          QueueName = ""
          PlanInput = emptyPlan },
        Cmd.none

    let private editRequest (context: RequestContext) field text =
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

    let update (services: Services) (msg: Msg) (model: Model) : Model * Cmd<Msg> =
        let manager = services.Manager

        let persistDir dir =
            manager.UpdateSettings { manager.Settings with SaveDirectory = dir }
            services.SaveSettings manager.Settings

        let userError text current = { current with Status = Some text; StatusError = true }, Cmd.none

        let addItems text addOnly context =
            let urls = Links.sources text
            match RequestContext.validate context with
            | Error message -> userError message model
            | Ok valid when urls.Length > 1 && valid = RequestContext.empty ->
                { model with
                    Drafts = urls |> Array.toList |> List.map (fun url ->
                        { Url = url; FileName = ""; Directory = model.SaveDir; Sha256 = ""; Category = model.Category })
                    BatchAddOnly = addOnly
                    OpenPanel = Some Batch }, Cmd.none
            | Ok valid ->
                match addUrls manager model addOnly valid text with
                | Error message -> userError message model
                | Ok note ->
                    let status = if addOnly && note = "" then "任务已加入队列，等待启动" else note
                    flash status ({ model with Url = ""; SaveDir = ""; FileName = ""; RequestContext = RequestContext.empty; ExpectedSha256 = "" }, Cmd.none)

        let queueAction action current =
            try
                action ()
                refreshQueues manager current, Cmd.none
            with
            | :? ArgumentException as ex -> userError ex.Message current
            | _ -> userError "无法更新队列，请检查计划和当前队列状态" current

        match msg with
        | OpenTools ->
            services.OpenTools()
            { model with ToolsOpen = true }, Cmd.none
        | ToolsClosed -> { model with ToolsOpen = false }, Cmd.none
        | DragChanged hovering -> { model with Dragging = hovering }, Cmd.none
        | SetCompactComposer compact -> { model with CompactComposer = compact }, Cmd.none
        | SelectTheme index when index >= 0 && index < 3 ->
            let choice = [|"dark"; "light"; "system"|][index]
            if choice <> model.ThemeMode then
                manager.WritePreference("theme", choice)
                Theme.apply Avalonia.Application.Current choice
            { model with ThemeMode = choice }, Cmd.none
        | SelectTheme _ -> model, Cmd.none
        | SetCloseToTray enabled ->
            manager.WritePreference("tray.close", if enabled then "true" else "false")
            { model with CloseToTray = enabled }, Cmd.none
        | SetClipboardEnabled enabled ->
            manager.WritePreference("clipboard.enabled", if enabled then "true" else "false")
            services.SetClipboardEnabled enabled
            { model with ClipboardEnabled = enabled }, Cmd.none
        | SetQuotaLimit text -> { model with QuotaLimitText = text }, Cmd.none
        | SetQuotaPeriod text -> { model with QuotaPeriodText = text }, Cmd.none
        | SaveQuota ->
            try
                let limit =
                    if String.IsNullOrWhiteSpace model.QuotaLimitText then 0L
                    else int64 (Decimal.Parse(model.QuotaLimitText, CultureInfo.InvariantCulture) * 1048576M)
                let minutes = Double.Parse(model.QuotaPeriodText, CultureInfo.InvariantCulture)
                manager.ConfigureQuota(limit, TimeSpan.FromMinutes minutes)
                flash "流量配额已保存" ({ model with Quota = manager.Quota }, Cmd.none)
            with _ -> userError "请填写有效的配额和周期；配额为空表示关闭，周期至少 1 秒" model
        | ClipboardObserved text ->
            if not model.ClipboardEnabled then model, Cmd.none
            elif model.Url <> "" || not model.Drafts.IsEmpty then
                flash "检测到剪贴板下载链接；当前表单有内容，可点“粘贴”导入" (model, Cmd.none)
            else
                { model with Url = text; Status = Some "已识别剪贴板下载链接，请确认保存选项后添加"; StatusError = false }, Cmd.none
        | SetUrl s -> { model with Url = s }, Cmd.none
        | SetSaveDir s -> { model with SaveDir = s }, Cmd.none
        | SetFileName s -> { model with FileName = s }, Cmd.none
        | MakeDefaultDirectory ->
            try
                if String.IsNullOrWhiteSpace model.SaveDir then invalidArg "directory" "请先填写或选择默认目录"
                let path = Path.GetFullPath model.SaveDir
                Directory.CreateDirectory path |> ignore
                persistDir path
                flash $"默认目录已设为 {path}" (model, Cmd.none)
            with :? ArgumentException as error -> userError error.Message model
        | EditDraft(index, field, text) ->
            let drafts =
                model.Drafts |> List.mapi (fun i draft ->
                    if i <> index then draft
                    else
                        match field with
                        | DraftName -> { draft with FileName = text }
                        | DraftDirectory -> { draft with Directory = text }
                        | DraftHash -> { draft with Sha256 = text })
            { model with Drafts = drafts }, Cmd.none
        | SelectDraftCategory(index, selected) ->
            let choices = None :: Some "" :: (model.Categories |> List.map (fun category -> Some category.Name))
            let drafts =
                model.Drafts |> List.mapi (fun i draft ->
                    if i = index then { draft with Category = choices |> List.tryItem selected |> Option.flatten } else draft)
            { model with Drafts = drafts }, Cmd.none
        | CancelBatch -> { model with Drafts = []; OpenPanel = None }, Cmd.none
        | ConfirmBatch ->
            let remaining = ResizeArray<Draft>()
            let errors = ResizeArray<string>()
            for draft in model.Drafts do
                try
                    manager.Add(draft.Url, draft.Directory, fileName = draft.FileName, expectedSha256 = draft.Sha256,
                                ?category = draft.Category, ?queueId = model.SelectedQueue, addOnly = model.BatchAddOnly) |> ignore
                with ex ->
                    remaining.Add draft
                    errors.Add ex.Message
            if errors.Count > 0 then
                userError (String.Join("；", errors)) { model with Drafts = List.ofSeq remaining }
            else
                flash $"已添加 {model.Drafts.Length} 个任务"
                    ({ model with Drafts = []; Url = ""; SaveDir = ""; FileName = ""; OpenPanel = None }, Cmd.none)
        | SetExpectedSha256 s -> { model with ExpectedSha256 = s }, Cmd.none
        | SelectCategory index ->
            let choices = None :: Some "" :: (model.Categories |> List.map (fun category -> Some category.Name))
            { model with Category = choices |> List.tryItem index |> Option.flatten }, Cmd.none
        | SetCategoryRules text -> { model with CategoryRulesText = text }, Cmd.none
        | SaveCategories ->
            try
                let rules = Classification.parse model.CategoryRulesText
                manager.SaveCategories rules
                flash "分类规则已保存" ({ model with Categories = rules; Category = None; OpenPanel = None }, Cmd.none)
            with :? ArgumentException as error -> userError error.Message model
        | Add addOnly -> addItems model.Url addOnly model.RequestContext
        | ToggleDetail id ->
            let selected = if model.DetailTask = Some id then None else Some id
            { model with DetailTask = selected; DetailExpected = ""; DetailDigest = ""; DetailBusy = false
                         DetailChunks = if selected.IsSome then manager.ChunkMap id else [||]
                         DetailQueue = manager.QueueOf id; ScannerEnabled = manager.ScannerSettings.Enabled }, Cmd.none
        | SetDetailExpected value -> { model with DetailExpected = value.Trim() }, Cmd.none
        | HashFile id | Rescan id ->
            let perform () = task {
                try
                    if msg = HashFile id then
                        let! digest = manager.HashFile(id, Threading.CancellationToken.None)
                        return Ok(Some digest)
                    else
                        let! result = manager.Rescan(id, Threading.CancellationToken.None)
                        return if result.Status = "passed" then Ok None else Error result.Message
                with _ -> return Error "无法读取文件或运行扫描器，请检查任务状态和文件路径"
            }
            { model with DetailBusy = true }, Cmd.OfTask.perform perform () (fun result -> DetailResult(id, result))
        | DetailResult(id, _) when model.DetailTask <> Some id -> model, Cmd.none
        | DetailResult(_, result) ->
            let next = { model with DetailBusy = false }
            match result with
            | Ok(Some hash) -> { next with DetailDigest = hash }, Cmd.none
            | Ok None -> flash "扫描通过" (next, Cmd.none)
            | Error error -> userError error next
        | EditSource id ->
            { model with ReplacementUrl = ""; ReplacementContext = None; OpenPanel = Some(RefreshSource id) }, Cmd.none
        | SetReplacementUrl url -> { model with ReplacementUrl = url }, Cmd.none
        | EditReplacementContext enabled ->
            { model with ReplacementContext = if enabled then Some RequestContext.empty else None }, Cmd.none
        | SetReplacementField(field, text) ->
            { model with ReplacementContext = model.ReplacementContext |> Option.map (fun c -> editRequest c field text) }, Cmd.none
        | SaveReplacement id ->
            try
                manager.UpdateSource(id, model.ReplacementUrl, ?requestContext = model.ReplacementContext)
                manager.Resume id
                flash "下载地址已更新" ({ model with OpenPanel = None; ReplacementUrl = ""; ReplacementContext = None }, Cmd.none)
            with
            | :? ArgumentException as e -> userError e.Message model
            | :? InvalidOperationException as e -> userError e.Message model
            | _ -> userError "无法保存下载地址" model
        | SetRequestField(field, text) ->
            let context = model.RequestContext
            let next = editRequest context field text
            { model with RequestContext = next }, Cmd.none
        | QueueChanged -> refreshQueues manager model, Cmd.none
        | SelectQueueIndex index ->
            let choices = None :: (model.Queues |> List.map Some)
            match List.tryItem index choices with
            | Some choice when Option.map (fun queue -> queue.Id) choice <> model.SelectedQueue ->
                let selected = choice |> Option.map (fun queue -> queue.Id)
                let plan = choice |> Option.bind (fun queue -> queue.Plan)
                let kind, exe, args =
                    match choice |> Option.map _.Completion with
                    | Some PlaySound -> 1, "", ""
                    | Some OpenFolder -> 2, "", ""
                    | Some(RunCommand(exe,args)) -> 3, exe, String.concat "\n" args
                    | Some ExitRay -> 4, "", ""
                    | _ -> 0, "", ""
                refreshQueues manager { model with SelectedQueue = selected; PlanInput = planInput plan; QueueName = ""
                                                   ActionKind = kind; ActionProgram = exe; ActionArgs = args }, Cmd.none
            | _ -> model, Cmd.none
        | SetQueueName name -> { model with QueueName = name }, Cmd.none
        | CreateQueue ->
            try
                let queue = manager.CreateQueue model.QueueName
                let next = { model with SelectedQueue = Some queue.Id; QueueName = ""; PlanInput = emptyPlan; ActionKind = 0; ActionProgram = ""; ActionArgs = "" }
                refreshQueues manager next, Cmd.none
            with
            | :? ArgumentException as ex -> userError ex.Message model
            | _ -> userError "无法创建队列" model
        | RenameQueue ->
            queueAction (fun () -> model.SelectedQueue |> Option.iter (fun id -> manager.RenameQueue(id, model.QueueName))) model
        | DeleteQueue ->
            queueAction (fun () -> model.SelectedQueue |> Option.iter manager.DeleteQueue)
                { model with SelectedQueue = None; QueueName = ""; PlanInput = emptyPlan }
        | MoveToQueue(id, index) ->
            match model.Queues |> List.tryItem index with
            | Some queue when manager.QueueOf id <> queue.Id ->
                queueAction (fun () -> manager.MoveToQueue(id, queue.Id)) { model with DetailQueue = queue.Id }
            | _ -> model, Cmd.none
        | ChooseAction index -> { model with ActionKind = index }, Cmd.none
        | SetActionProgram text -> { model with ActionProgram = text }, Cmd.none
        | SetActionArgs text -> { model with ActionArgs = text }, Cmd.none
        | SaveAction ->
            let action =
                match model.ActionKind with
                | 1 -> PlaySound | 2 -> OpenFolder | 4 -> ExitRay
                | 3 ->
                    let args = if model.ActionArgs = "" then [] else model.ActionArgs.Replace("\r","").Split('\n') |> Array.toList
                    RunCommand(model.ActionProgram.Trim(), args)
                | _ -> NoAction
            queueAction (fun () -> model.SelectedQueue |> Option.iter (fun id -> manager.SetCompletionAction(id, action))) model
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

            let categories =
                match evt with
                | TaskAdded info | TaskUpdated info ->
                    match manager.CategoryOf info.Id with
                    | Some name -> model.TaskCategories.Add(info.Id, name)
                    | None -> model.TaskCategories.Remove info.Id
                | TaskRemoved id -> model.TaskCategories.Remove id
            let scans =
                match evt with
                | TaskAdded info | TaskUpdated info ->
                    match manager.ScanOf info.Id with
                    | Some result -> model.ScanResults.Add(info.Id, result)
                    | None -> model.ScanResults.Remove info.Id
                | TaskRemoved id -> model.ScanResults.Remove id
            let chunks =
                match evt with
                | TaskUpdated info when model.DetailTask = Some info.Id -> manager.ChunkMap info.Id
                | _ -> model.DetailChunks
            { model with Tasks = tasks; DetailChunks = chunks; TaskCategories = categories; ScanResults = scans; Quota = manager.Quota }, Cmd.none
        | RefreshTasks -> refreshQueues manager { model with Tasks = manager.Snapshot() }, Cmd.none
        | ClearStatus -> { model with Status = None; StatusError = false }, Cmd.none
        | SetStatus s -> { model with Status = Some s; StatusError = true }, Cmd.none
        | SetSort i when i >= 0 && i <= 5 -> { model with SortIndex = i }, Cmd.none
        | SetSort _ -> model, Cmd.none
        | SelectFacet facet -> { model with Facet = facet }, Cmd.none
        | SampleSpeed ->
            let tasks = manager.Snapshot()
            let total = tasks |> List.sumBy (fun t -> if t.State = Running then t.Progress.BytesPerSecond else 0L)
            let chunks =
                match model.DetailTask with
                | Some id when tasks |> List.exists (fun t -> t.Id = id && t.State = Running) -> manager.ChunkMap id
                | _ -> model.DetailChunks
            { model with Tasks = tasks; DetailChunks = chunks; SpeedSamples = total :: List.truncate 29 model.SpeedSamples }, Cmd.none
        | ShowSettings -> { model with OpenPanel = Some Settings }, Cmd.none
        | SetSearch text -> { model with Search = text }, Cmd.none
        | Dismiss when model.PendingRemove.IsSome -> { model with PendingRemove = None }, Cmd.none
        | Dismiss when model.OpenPanel = Some Batch -> { model with OpenPanel = None; Drafts = [] }, Cmd.none
        | Dismiss -> { model with OpenPanel = None }, Cmd.none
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
                    SaveDirectory = manager.Settings.SaveDirectory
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
                    AppliedLimit = next.SpeedLimitBytesPerSecond
                    LimitText = limitText next
                    OpenPanel = None },
                 Cmd.none)
        | PickFolder ->
            model, Cmd.OfTask.perform services.PickFolder () FolderPicked
        | FolderPicked path ->
            match path with
            | Some dir when dir <> "" ->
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

    let subscribe (services: Services) (_model: Model) : Sub<Msg> =
        let manager = services.Manager
        let start (dispatch: Dispatch<Msg>) =
            let subscription =
                manager.Events.Subscribe(fun evt ->
                    Dispatcher.UIThread.Post(fun () -> dispatch (EngineEvent evt)))
            Dispatcher.UIThread.Post(fun () -> dispatch RefreshTasks)
            subscription

        let queue (dispatch: Dispatch<Msg>) =
            manager.QueueChanged.Subscribe(fun () ->
                Dispatcher.UIThread.Post(fun () -> dispatch QueueChanged))

        let clipboard dispatch =
            services.ClipboardChanged.Subscribe(fun text ->
                Dispatcher.UIThread.Post(fun () -> dispatch (ClipboardObserved text)))
        let samples dispatch =
            let timer = DispatcherTimer(Interval = TimeSpan.FromSeconds 1.)
            timer.Tick.Add(fun _ -> dispatch SampleSpeed)
            timer.Start()
            { new IDisposable with member _.Dispose() = timer.Stop() }
        [ ["speed"], samples; [ "engine" ], start; [ "queue" ], queue; [ "clipboard" ], clipboard ]
