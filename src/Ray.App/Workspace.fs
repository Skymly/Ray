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

    type Page =
        | TaskList
        | Tools
        | Settings
        | Categories
        | Batch
        | NewQueue
        | RefreshSource of TaskId

    type QueueSection =
        | Schedule
        | Manage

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

    type SettingsDraft =
        { ThemeMode: string
          CloseToTray: bool
          ClipboardEnabled: bool
          ConnText: string
          ConcurrentText: string
          LimitText: string
          QuotaLimitText: string
          QuotaPeriodText: string }

    type CategoryRuleField = RuleName | RuleExtensions | RuleDirectory

    type CategoryRuleDraft = { Id: Guid; Rule: FileCategory }

    type Services =
        { Manager: DownloadManager
          PickFolder: unit -> Threading.Tasks.Task<string option>
          PickTorrents: unit -> Threading.Tasks.Task<string list>
          ReadClipboard: unit -> Threading.Tasks.Task<string option>
          OpenPath: string -> unit
          RevealPath: string -> unit
          CopyText: string -> unit
          ClipboardChanged: IEvent<string>
          SetClipboardEnabled: bool -> unit
          SaveSettings: EngineSettings -> unit }

    type Model =
        { Url: string
          SaveDir: string
          FileName: string
          Drafts: Draft list
          BatchAddOnly: bool
          SettingsDraft: SettingsDraft
          ClipboardEnabled: bool
          Quota: QuotaSnapshot
          Tasks: TaskInfo list
          Status: string option
          SortIndex: int
          Facet: string
          SpeedSamples: int64 list
          Search: string
          Dragging: bool
          AppliedLimit: int64 option
          Filter: TaskFilter
          Page: Page
          MoreOptions: bool
          RequestOptions: bool
          QueueSection: QueueSection option
          TargetQueue: Guid option
          BatchQueue: Guid option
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
          CategoryRules: CategoryRuleDraft list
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
        | SetSaveDir of string
        | SetFileName of string
        | MakeDefaultDirectory
        | EditDraft of int * DraftField * string
        | SelectDraftCategory of int * int
        | ConfirmBatch
        | CancelBatch
        | SetExpectedSha256 of string
        | SelectCategory of int
        | SaveCategories
        | AddCategoryRule
        | EditCategoryRule of Guid * CategoryRuleField * string
        | RemoveCategoryRule of Guid
        | PickCategoryRuleDirectory of Guid
        | CategoryRuleDirectoryPicked of Guid * string option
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
        | Dismiss
        | SetFilter of TaskFilter
        | Navigate of Page
        | SelectQueue of Guid
        | ToggleMoreOptions
        | ToggleRequestOptions
        | ToggleQueueSection of QueueSection
        | ToggleClipboard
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

    let private quotaLimitText (quota: QuotaSnapshot) =
        if quota.LimitBytes > 0L then (decimal quota.LimitBytes / 1048576M).ToString(CultureInfo.InvariantCulture) else ""

    let private quotaPeriodText (quota: QuotaSnapshot) =
        (decimal quota.PeriodSeconds / 60M).ToString(CultureInfo.InvariantCulture)

    let private settingsDraft (manager: DownloadManager) (settings: EngineSettings) (quota: QuotaSnapshot) : SettingsDraft =
        { ThemeMode = Theme.mode (manager.ReadPreference "theme")
          CloseToTray = manager.ReadPreference "tray.close" = Some "true"
          ClipboardEnabled = manager.ReadPreference "clipboard.enabled" = Some "true"
          ConnText = string settings.ConnectionsPerTask
          ConcurrentText = string settings.MaxConcurrentTasks
          LimitText = limitText settings
          QuotaLimitText = quotaLimitText quota
          QuotaPeriodText = quotaPeriodText quota }

    let private categoryDraft rule : CategoryRuleDraft = { Id = Guid.NewGuid(); Rule = rule }

    let private editCategoryRule id field text (rules: CategoryRuleDraft list) =
        rules |> List.map (fun draft ->
            if draft.Id <> id then draft
            else
                match field with
                | RuleName -> { draft with Rule = { draft.Rule with Name = text } }
                | RuleExtensions -> { draft with Rule = { draft.Rule with Extensions = text } }
                | RuleDirectory -> { draft with Rule = { draft.Rule with Directory = text } })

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
                    manager.Add(url, model.SaveDir, ?queueId = model.TargetQueue, addOnly = addOnly, requestContext = context,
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

    let targetQueues (queues: DownloadQueue list) =
        queues |> List.filter (fun q -> q.Id <> DownloadQueue.DefaultId)

    let private refreshQueues (manager: DownloadManager) (model: Model) =
        let queues = manager.Queues()
        let retain id =
            id |> Option.filter (fun selected -> queues |> List.exists (fun q -> q.Id = selected))
        let selectedQueue = retain model.SelectedQueue
        { model with
            Queues = queues
            Quota = manager.Quota
            SelectedQueue = selectedQueue
            TargetQueue = retain model.TargetQueue
            BatchQueue = retain model.BatchQueue
            QueueOrder =
                selectedQueue
                |> Option.map (fun id -> manager.QueueTasks(id) |> List.map (fun item -> item.Id))
                |> Option.defaultValue [] }

    let init (services: Services) () : Model * Cmd<Msg> =
        let settings = services.Manager.Settings
        let quota = services.Manager.Quota
        let categories = services.Manager.Categories()
        let draft = settingsDraft services.Manager settings quota
        let tasks = services.Manager.Snapshot()
        let paused = tasks |> List.filter (fun t -> t.State = Paused) |> List.length

        { Model.Url = ""
          SaveDir = ""
          FileName = ""
          Drafts = []
          BatchAddOnly = false
          SettingsDraft = draft
          ClipboardEnabled = draft.ClipboardEnabled
          Quota = quota
          Tasks = tasks
          Status = if paused > 0 then Some $"已恢复 {tasks.Length} 个任务，其中 {paused} 个已暂停" else None
          SortIndex = 0
          Facet = ""
          SpeedSamples = []
          Search = ""
          Dragging = false
          AppliedLimit = settings.SpeedLimitBytesPerSecond
          Filter = All
          Page = TaskList
          MoreOptions = false
          RequestOptions = false
          QueueSection = None
          TargetQueue = None
          BatchQueue = None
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
          Categories = categories
          Category = None
          CategoryRules = List.map categoryDraft categories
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

        let editSettings change = { model with SettingsDraft = change model.SettingsDraft }, Cmd.none

        let addItems text addOnly context =
            let urls = Links.sources text
            match RequestContext.validate context with
            | Error message -> userError message model
            | Ok valid when urls.Length > 1 && valid = RequestContext.empty ->
                if not model.Drafts.IsEmpty then
                    userError "请先确认或取消现有的批量任务" { model with Page = Batch }
                else
                    { model with
                        Drafts = urls |> Array.toList |> List.map (fun url ->
                            { Url = url; FileName = ""; Directory = model.SaveDir; Sha256 = ""; Category = model.Category })
                        BatchAddOnly = addOnly
                        BatchQueue = model.TargetQueue
                        Page = Batch }, Cmd.none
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
        | OpenTools -> { model with Page = Tools }, Cmd.none
        | DragChanged hovering -> { model with Dragging = hovering }, Cmd.none
        | SelectTheme index when index >= 0 && index < 3 ->
            editSettings (fun draft -> { draft with ThemeMode = [|"dark"; "light"; "system"|][index] })
        | SelectTheme _ -> model, Cmd.none
        | SetCloseToTray enabled -> editSettings (fun draft -> { draft with CloseToTray = enabled })
        | SetClipboardEnabled enabled -> editSettings (fun draft -> { draft with ClipboardEnabled = enabled })
        | ToggleClipboard ->
            let enabled = not model.ClipboardEnabled
            manager.WritePreference("clipboard.enabled", if enabled then "true" else "false")
            services.SetClipboardEnabled enabled
            { model with ClipboardEnabled = enabled
                         SettingsDraft = { model.SettingsDraft with ClipboardEnabled = enabled } }, Cmd.none
        | SetQuotaLimit text -> editSettings (fun draft -> { draft with QuotaLimitText = text })
        | SetQuotaPeriod text -> editSettings (fun draft -> { draft with QuotaPeriodText = text })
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
        | CancelBatch -> { model with Drafts = []; BatchQueue = None; Page = TaskList }, Cmd.none
        | ConfirmBatch ->
            let remaining = ResizeArray<Draft>()
            let errors = ResizeArray<string>()
            for draft in model.Drafts do
                try
                    manager.Add(draft.Url, draft.Directory, fileName = draft.FileName, expectedSha256 = draft.Sha256,
                                ?category = draft.Category, ?queueId = model.BatchQueue, addOnly = model.BatchAddOnly) |> ignore
                with ex ->
                    remaining.Add draft
                    errors.Add ex.Message
            if errors.Count > 0 then
                userError (String.Join("；", errors)) { model with Drafts = List.ofSeq remaining }
            else
                flash $"已添加 {model.Drafts.Length} 个任务"
                    ({ model with Drafts = []; Url = ""; SaveDir = ""; FileName = ""; BatchQueue = None; Page = TaskList }, Cmd.none)
        | SetExpectedSha256 s -> { model with ExpectedSha256 = s }, Cmd.none
        | SelectCategory index ->
            let choices = None :: Some "" :: (model.Categories |> List.map (fun category -> Some category.Name))
            { model with Category = choices |> List.tryItem index |> Option.flatten }, Cmd.none
        | SaveCategories ->
            try
                let rules = model.CategoryRules |> List.map _.Rule
                let fields = rules |> List.collect (fun rule -> [ rule.Name; rule.Extensions; rule.Directory ])
                if fields |> List.exists (fun (value: string) -> value.IndexOfAny([|'|'; '\r'; '\n'|]) >= 0) then
                    invalidArg "rules" "分类名称、扩展名和目录不能包含 | 或换行"
                manager.SaveCategories (rules |> List.map (fun rule -> { rule with Name = rule.Name.Trim() }))
                let saved = manager.Categories()
                let categoryRules =
                    if saved.Length = model.CategoryRules.Length then
                        List.map2 (fun draft rule -> { draft with Rule = rule }) model.CategoryRules saved
                    else
                        List.map categoryDraft saved
                let categoryPrefix = "分类 · "
                let facet =
                    if model.Facet.StartsWith categoryPrefix then
                        let name = model.Facet.Substring categoryPrefix.Length
                        if saved |> List.exists (fun rule -> rule.Name = name) then model.Facet else ""
                    else model.Facet
                flash "分类规则已保存" ({ model with Categories = saved; CategoryRules = categoryRules; Category = None; Facet = facet }, Cmd.none)
            with :? ArgumentException as error -> userError error.Message model
        | AddCategoryRule ->
            { model with CategoryRules = model.CategoryRules @ [ categoryDraft { Name = ""; Extensions = ""; Directory = "" } ] }, Cmd.none
        | EditCategoryRule(id, field, text) ->
            { model with CategoryRules = editCategoryRule id field text model.CategoryRules }, Cmd.none
        | RemoveCategoryRule id ->
            { model with CategoryRules = model.CategoryRules |> List.filter (fun draft -> draft.Id <> id) }, Cmd.none
        | PickCategoryRuleDirectory id ->
            model, Cmd.OfTask.perform services.PickFolder () (fun path -> CategoryRuleDirectoryPicked(id, path))
        | CategoryRuleDirectoryPicked(_, None) -> model, Cmd.none
        | CategoryRuleDirectoryPicked(id, Some path) ->
            { model with CategoryRules = editCategoryRule id RuleDirectory path model.CategoryRules }, Cmd.none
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
            { model with ReplacementUrl = ""; ReplacementContext = None; Page = RefreshSource id }, Cmd.none
        | SetReplacementUrl url -> { model with ReplacementUrl = url }, Cmd.none
        | EditReplacementContext enabled ->
            { model with ReplacementContext = if enabled then Some RequestContext.empty else None }, Cmd.none
        | SetReplacementField(field, text) ->
            { model with ReplacementContext = model.ReplacementContext |> Option.map (fun c -> editRequest c field text) }, Cmd.none
        | SaveReplacement id ->
            try
                manager.UpdateSource(id, model.ReplacementUrl, ?requestContext = model.ReplacementContext)
                manager.Resume id
                flash "下载地址已更新" ({ model with Page = TaskList; ReplacementUrl = ""; ReplacementContext = None }, Cmd.none)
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
            match List.tryItem index (None :: (targetQueues model.Queues |> List.map (fun q -> Some q.Id))) with
            | Some queue -> { model with TargetQueue = queue }, Cmd.none
            | None -> model, Cmd.none
        | SelectQueue id ->
            match model.Queues |> List.tryFind (fun queue -> queue.Id = id) with
            | None -> model, Cmd.none
            | Some queue when model.SelectedQueue = Some id -> { model with Page = TaskList }, Cmd.none
            | Some queue ->
                let kind, exe, args =
                    match queue.Completion with
                    | PlaySound -> 1, "", ""
                    | OpenFolder -> 2, "", ""
                    | RunCommand(exe, args) -> 3, exe, String.concat "\n" args
                    | ExitRay -> 4, "", ""
                    | NoAction -> 0, "", ""
                refreshQueues manager { model with Page = TaskList; Filter = All; SelectedQueue = Some id
                                                   PlanInput = planInput queue.Plan; QueueName = ""; QueueSection = None
                                                   ActionKind = kind; ActionProgram = exe; ActionArgs = args }, Cmd.none
        | SetQueueName name -> { model with QueueName = name }, Cmd.none
        | CreateQueue ->
            try
                let queue = manager.CreateQueue model.QueueName
                let next = { model with Page = TaskList; Filter = All; QueueSection = None; SelectedQueue = Some queue.Id; QueueName = ""; PlanInput = emptyPlan; ActionKind = 0; ActionProgram = ""; ActionArgs = "" }
                refreshQueues manager next, Cmd.none
            with
            | :? ArgumentException as ex -> userError ex.Message model
            | _ -> userError "无法创建队列" model
        | RenameQueue ->
            match model.SelectedQueue with
            | Some id ->
                try
                    if String.IsNullOrWhiteSpace model.QueueName then invalidArg "name" "请先填写新的队列名称"
                    manager.RenameQueue(id, model.QueueName)
                    refreshQueues manager { model with QueueName = "" }, Cmd.none
                with
                | :? ArgumentException as ex -> userError ex.Message model
                | _ -> userError "无法更新队列，请检查计划和当前队列状态" model
            | None -> model, Cmd.none
        | DeleteQueue ->
            match model.SelectedQueue with
            | Some id ->
                try
                    manager.DeleteQueue id
                    refreshQueues manager { model with Filter = All; SelectedQueue = None; QueueName = ""; PlanInput = emptyPlan; QueueSection = None }, Cmd.none
                with
                | :? ArgumentException as ex -> userError ex.Message model
                | _ -> userError "无法更新队列，请检查计划和当前队列状态" model
            | None -> model, Cmd.none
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
        | ShowSettings -> { model with Page = Settings }, Cmd.none
        | Navigate Batch when model.Drafts.IsEmpty -> model, Cmd.none
        | Navigate NewQueue when model.Page <> NewQueue -> { model with Page = NewQueue; QueueName = "" }, Cmd.none
        | Navigate page -> { model with Page = page }, Cmd.none
        | ToggleMoreOptions -> { model with MoreOptions = not model.MoreOptions; RequestOptions = false }, Cmd.none
        | ToggleRequestOptions -> { model with RequestOptions = not model.RequestOptions }, Cmd.none
        | ToggleQueueSection section ->
            { model with QueueSection = if model.QueueSection = Some section then None else Some section }, Cmd.none
        | SetSearch text -> { model with Search = text }, Cmd.none
        | Dismiss when model.Page = TaskList && model.PendingRemove.IsSome -> { model with PendingRemove = None }, Cmd.none
        | Dismiss when model.Page = Batch -> { model with Page = TaskList; Drafts = []; BatchQueue = None }, Cmd.none
        | Dismiss when model.Page <> TaskList ->
            { model with Page = TaskList; ReplacementUrl = ""; ReplacementContext = None }, Cmd.none
        | Dismiss when model.RequestOptions -> { model with RequestOptions = false }, Cmd.none
        | Dismiss when model.MoreOptions -> { model with MoreOptions = false }, Cmd.none
        | Dismiss -> { model with QueueSection = None }, Cmd.none
        | SetFilter f ->
            { model with Page = TaskList; Filter = f; SelectedQueue = None; QueueOrder = []; QueueSection = None; QueueName = "" }, Cmd.none
        | SetConnText s -> editSettings (fun draft -> { draft with ConnText = s })
        | SetConcurrentText s -> editSettings (fun draft -> { draft with ConcurrentText = s })
        | SetLimitText s -> editSettings (fun draft -> { draft with LimitText = s })
        | ApplySettings ->
            try
                let draft = model.SettingsDraft
                let current = manager.Settings
                let quota = manager.Quota
                let positive label (value: string) =
                    match Int32.TryParse(value.Trim()) with
                    | true, n when n > 0 -> n
                    | _ -> invalidArg "settings" $"{label}必须是正整数"
                let transferLimit =
                    if draft.LimitText = limitText current then current.SpeedLimitBytesPerSecond
                    elif String.IsNullOrWhiteSpace draft.LimitText then None
                    else
                        match Int64.TryParse(draft.LimitText.Trim()) with
                        | true, 0L -> None
                        | true, n when n > 0L && n <= Int64.MaxValue / 1024L -> Some (n * 1024L)
                        | _ -> invalidArg "settings" "速度上限须为非负整数（KB/s），留空表示不限速"
                let parseQuota message (value: string) =
                    match Decimal.TryParse(value.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture) with
                    | true, n -> n
                    | _ -> invalidArg "quota" message
                let quotaError = "请填写有效的周期流量配额（MiB），留空表示关闭"
                let periodError = "配额周期范围为 1 秒至 366 天，请以分钟填写"
                let quotaLimit =
                    if draft.QuotaLimitText = quotaLimitText quota then quota.LimitBytes
                    elif String.IsNullOrWhiteSpace draft.QuotaLimitText then 0L
                    else
                        let mib = parseQuota quotaError draft.QuotaLimitText
                        if mib < 0M || mib > decimal Int64.MaxValue / 1048576M then invalidArg "quota" quotaError
                        int64 (mib * 1048576M)
                let periodSeconds =
                    if draft.QuotaPeriodText = quotaPeriodText quota then quota.PeriodSeconds
                    else
                        let minutes = parseQuota periodError draft.QuotaPeriodText
                        if minutes < 0M || minutes > 527040M then invalidArg "quota" periodError
                        let seconds = minutes * 60M
                        if seconds < 1M then invalidArg "quota" periodError
                        int64 seconds
                let next =
                    { current with ConnectionsPerTask = positive "每任务连接数" draft.ConnText
                                   MaxConcurrentTasks = positive "同时下载数" draft.ConcurrentText
                                   SpeedLimitBytesPerSecond = transferLimit }
                    |> EngineSettings.clamp
                if quotaLimit <> quota.LimitBytes || periodSeconds <> quota.PeriodSeconds then
                    manager.ConfigureQuota(quotaLimit, TimeSpan.FromSeconds(float periodSeconds))
                if next <> current then
                    manager.UpdateSettings next
                    services.SaveSettings next
                if Theme.mode (manager.ReadPreference "theme") <> draft.ThemeMode then
                    manager.WritePreference("theme", draft.ThemeMode)
                    Theme.apply Avalonia.Application.Current draft.ThemeMode
                if (manager.ReadPreference "tray.close" = Some "true") <> draft.CloseToTray then
                    manager.WritePreference("tray.close", if draft.CloseToTray then "true" else "false")
                if draft.ClipboardEnabled <> model.ClipboardEnabled then
                    manager.WritePreference("clipboard.enabled", if draft.ClipboardEnabled then "true" else "false")
                    services.SetClipboardEnabled draft.ClipboardEnabled
                let appliedQuota = manager.Quota
                flash "设置已保存"
                    ({ model with SettingsDraft = settingsDraft manager next appliedQuota
                                  ClipboardEnabled = draft.ClipboardEnabled
                                  AppliedLimit = next.SpeedLimitBytesPerSecond; Quota = appliedQuota }, Cmd.none)
            with
            | :? ArgumentException as error -> userError error.Message model
            | :? OverflowException -> userError "配额或周期超出有效范围" model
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
