module Ray.App.Panels

open System
open Avalonia
open Avalonia.Controls
open Avalonia.FuncUI
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.Types
open Avalonia.Input
open Avalonia.Layout
open Avalonia.Media
open Ray.Engine
open Ray.Core
open Ray.App.UiComponents
open Ray.App.Workspace

let categoryPicker name (model: Model) selected changed =
    let choices = None :: Some "" :: (model.Categories |> List.map (fun category -> Some category.Name))
    ComboBox.create [
        if name <> "" then ComboBox.name name
        ComboBox.dataItems ("自动分类" :: "不分类" :: (model.Categories |> List.map _.Name))
        ComboBox.selectedIndex (choices |> List.tryFindIndex ((=) selected) |> Option.defaultValue 0)
        ComboBox.onSelectedIndexChanged changed
    ]

let private check (label: string) (value: bool) changed =
    CheckBox.create [
        CheckBox.content label
        CheckBox.isChecked value
        CheckBox.onIsCheckedChanged (fun event ->
            match event.Source with
            | :? CheckBox as control -> changed (control.IsChecked.GetValueOrDefault())
            | _ -> ())
    ]

let private parameters prefix (c: RequestContext) changed =
    let automationName key =
        prefix +
        match key with
        | Cookie -> "Cookie"
        | Referer -> "Referer"
        | UserAgent -> "UserAgent"
        | Authorization -> "Authorization"
        | SiteUsername -> "Username"
        | SitePassword -> "Password"
        | ProxyUrl -> "ProxyUrl"
        | ProxyUsername -> "ProxyUsername"
        | ProxyPassword -> "ProxyPassword"
    let parameter label key value secret =
        field label (TextBox.create [
            TextBox.name (automationName key)
            accessible label
            TextBox.text value
            if secret then TextBox.passwordChar '●'
            TextBox.onTextChanged (fun text -> changed (key, text))
        ])
    stack 9. [
        title "请求头"
        columns "*,*,*" 10. [ parameter "Cookie" Cookie c.Cookie true; parameter "Referer" Referer c.Referer true; parameter "User-Agent" UserAgent c.UserAgent false ]
        parameter "Authorization" Authorization c.Authorization true
        title "站点与代理凭据"
        columns "*,*" 10. [ parameter "站点 / FTP 用户名" SiteUsername c.Username false; parameter "站点 / FTP 密码" SitePassword c.Password true ]
        columns "*,*,*" 10. [ parameter "代理地址（HTTP/HTTPS）" ProxyUrl c.ProxyUrl false; parameter "代理用户名" ProxyUsername c.ProxyUsername false; parameter "代理密码" ProxyPassword c.ProxyPassword true ]
    ]

let request model dispatch =
    stack 9. [
        field "文件校验 · SHA-256" (edit "ExpectedSha256" "预期 SHA-256（可选，64 位十六进制）" model.ExpectedSha256 (SetExpectedSha256 >> dispatch))
        parameters "Request" model.RequestContext (SetRequestField >> dispatch)
    ]

let private replacement id model dispatch =
    stack 8. [
        field "新下载地址" (edit "ReplacementUrl" "粘贴新的下载地址" model.ReplacementUrl (SetReplacementUrl >> dispatch))
        check "替换请求参数（同一站点默认沿用原参数）" model.ReplacementContext.IsSome (EditReplacementContext >> dispatch)
        match model.ReplacementContext with
        | Some context -> parameters "Replacement" context (SetReplacementField >> dispatch)
        | None -> ()
        button "primary" "保存并继续" "验证源文件并继续下载" (SaveReplacement id) dispatch
    ]

let newQueue model dispatch =
    card (Thickness 16.) (stack 10. [
        field "队列名称" (TextBox.create [
            TextBox.name "NewQueueName"
            TextBox.placeHolderText "例如：夜间下载"
            TextBox.text model.QueueName
            TextBox.onTextChanged (SetQueueName >> dispatch)
            TextBox.onKeyDown (fun e ->
                if e.Key = Key.Enter then
                    e.Handled <- true
                    dispatch CreateQueue)
        ])
        row 8. [
            button "primary" "创建队列" "创建并查看队列" CreateQueue dispatch
            button "quiet" "取消" "返回任务" (Navigate TaskList) dispatch
        ]
    ])

let queueBar (queue: DownloadQueue) model dispatch =
    let input = model.PlanInput
    let state = if queue.IsRunning then "运行中" else "已停止"
    let toggle = if queue.IsRunning then "停止队列" else "启动队列"
    let disclosure section label =
        button (if model.QueueSection = Some section then "selected" else "secondary") label label (ToggleQueueSection section) dispatch
    let date name label hint value key =
        field label (edit name hint value (fun text -> dispatch (SetPlanText(key, text))))
    let scheduleSection =
        Border.create [
            Border.child (stack 8. [
                columns "*,*,*" 8. [
                    date "ScheduleStart" "开始时间" "开始 yyyy-MM-dd HH:mm" input.Start PlanStart
                    date "ScheduleStop" "停止时间" "停止（可选）" input.Stop PlanStop
                    date "ScheduleInterval" "周期（分钟）" "周期间隔（分钟）" input.RepeatMinutes PlanInterval
                ]
                check "每个周期重新下载已完成的 HTTP/HLS 任务" input.RedownloadCompleted (SetPlanRedownload >> dispatch)
                caption "计划使用本地时间，在 Ray 运行时触发。重新下载会保留原文件。"
                row 6. [
                    button "primary" "保存计划" "保存当前队列的定时计划" SavePlan dispatch
                    if queue.Plan.IsSome then button "quiet" "清除计划" "移除此队列的定时计划" ClearPlan dispatch
                ]
            ])
        ] |> View.withKey "schedule-section"
    let manageSection =
        Border.create [
            Border.child (stack 8. [
                if queue.Id <> DownloadQueue.DefaultId then
                    columns "*,Auto" 8. [
                        field "队列名称" (edit "QueueManagementName" "队列名称" model.QueueName (SetQueueName >> dispatch))
                        row 5. [
                            button "small" "重命名" "使用左侧输入框中的名称" RenameQueue dispatch
                            button "danger" "删除队列" "将成员按原顺序迁回默认队列" DeleteQueue dispatch
                        ]
                    ]
                else
                    caption "默认队列不能重命名或删除，仍可配置计划与完成动作。"
                columns "Auto,*,Auto" 8. [
                    caption "队列完成后"
                    ComboBox.create [
                        ComboBox.name "CompletionAction"
                        ComboBox.dataItems ["无动作"; "播放提示音"; "打开最后完成目录"; "运行命令"; "退出 Ray（倒计时）"]
                        ComboBox.selectedIndex model.ActionKind
                        ComboBox.onSelectedIndexChanged (ChooseAction >> dispatch)
                    ]
                    button "secondary" "保存动作" "在队列任务全部完成时执行一次" SaveAction dispatch
                ]
                if model.ActionKind = 3 then
                    edit "ActionProgram" "程序路径" model.ActionProgram (SetActionProgram >> dispatch)
                    TextBox.create [
                        TextBox.name "ActionArgs"
                        TextBox.acceptsReturn true
                        TextBox.text model.ActionArgs
                        TextBox.placeHolderText "每行一个参数，{file} 表示最后完成的路径"
                        TextBox.onTextChanged (SetActionArgs >> dispatch)
                    ]
            ])
        ] |> View.withKey "manage-section"
    card (Thickness(10., 7.)) (stack 8. [
        columns "*,Auto" 6. [
            row 6. [
                dot (if queue.IsRunning then Theme.green else Theme.amber)
                caption state
            ]
            row 5. [
                button "secondary" toggle toggle ToggleQueue dispatch
                if queue.IsRunning then button "secondary" "启动等待任务" "立即启动等待中的任务" StartWaitingTasks dispatch
                disclosure Schedule "定时计划"
                disclosure Manage "管理队列"
            ]
        ]
        match model.QueueSection with
        | Some Schedule -> scheduleSection
        | Some Manage -> manageSection
        | None -> ()
    ])

let private batch model dispatch =
    stack 6. [
        for index, draft in List.indexed model.Drafts do
            card (Thickness(10., 7.)) (stack 5. [
                TextBlock.create [
                    TextBlock.text draft.Url
                    TextBlock.tip draft.Url
                    TextBlock.textTrimming TextTrimming.CharacterEllipsis
                ]
                columns "*,1.3*,*,0.8*" 8. [
                    for key, hint, value in [ DraftName, "文件名", draft.FileName; DraftDirectory, "本次目录", draft.Directory; DraftHash, "预期 SHA-256", draft.Sha256 ] do
                        edit "" hint value (fun text -> dispatch (EditDraft(index, key, text)))
                    categoryPicker "" model draft.Category (fun i -> dispatch (SelectDraftCategory(index, i)))
                ]
            ])
    ]

let private settingsPage model dispatch =
    let draft = model.SettingsDraft
    let quota = model.Quota
    let group label fields = card (Thickness(14., 12.)) (stack 9. [ yield title label; yield! fields ])
    let input label id hint value message = field label (edit id hint value (message >> dispatch))
    let toggle name label description (enabled: bool) send =
        columns "*,Auto" 8. [
            stack 3. [ title label; caption description ]
            ToggleSwitch.create [
                ToggleSwitch.name name
                accessible label
                ToggleSwitch.onContent "开"
                ToggleSwitch.offContent "关"
                ToggleSwitch.isChecked enabled
                ToggleSwitch.onIsCheckedChanged (fun event ->
                    match event.Source with
                    | :? ToggleSwitch as control -> dispatch (send (control.IsChecked.GetValueOrDefault()))
                    | _ -> ())
            ]
        ]
    let body = stack 10. [
        group "外观与常规" [
            columns "*,168" 10. [
                stack 3. [ title "外观主题"; caption "深色、浅色，或跟随系统外观。" ]
                ComboBox.create [
                    ComboBox.name "ThemeMode"
                    ComboBox.dataItems [ "深色"; "浅色"; "跟随系统" ]
                    ComboBox.selectedIndex (if draft.ThemeMode = "system" then 2 elif draft.ThemeMode = "light" then 1 else 0)
                    ComboBox.onSelectedIndexChanged (SelectTheme >> dispatch)
                ]
            ]
        ]
        group "剪贴板与托盘" [
            toggle "ClipboardEnabled" "自动监测 Windows 剪贴板下载链接" "发现链接时填入快速添加栏，等待确认。" draft.ClipboardEnabled SetClipboardEnabled
            toggle "CloseToTray" "关闭窗口时最小化到托盘" "保留后台下载，托盘菜单可退出 Ray。" draft.CloseToTray SetCloseToTray
        ]
        group "传输性能" [
            columns "*,*,*" 10. [
                input "同时下载" "同时下载" "1–20 个任务" draft.ConcurrentText SetConcurrentText
                input "每任务连接" "每任务连接" "1–64 个 HTTP 连接" draft.ConnText SetConnText
                input "速度上限（KB/s）" "速度上限" "留空不限速" draft.LimitText SetLimitText
            ]
        ]
        group "周期流量配额" [
            columns "*,*" 10. [
                input "配额（MiB）" "周期配额" "留空关闭" draft.QuotaLimitText SetQuotaLimit
                input "周期（分钟）" "配额周期" "可填小数" draft.QuotaPeriodText SetQuotaPeriod
            ]
            if quota.LimitBytes > 0L then
                caption $"已用 {Format.bytes quota.UsedBytes} / {Format.bytes quota.LimitBytes}"
                ProgressBar.create [ ProgressBar.maximum (float quota.LimitBytes); ProgressBar.value (float quota.UsedBytes) ]
                let reset = quota.PeriodStarted.AddSeconds(float quota.PeriodSeconds).ToLocalTime().ToString("MM-dd HH:mm:ss")
                caption $"下次重置 {reset}"
            else
                caption "配额未启用"
        ]
    ]
    Grid.create [
        Grid.maxWidth 720.
        Grid.horizontalAlignment HorizontalAlignment.Stretch
        Grid.rowDefinitions "Auto,*,Auto"
        Grid.rowSpacing 10.
        Grid.children [
            stack 4. [ pageTitle "设置"; caption "管理 Ray 的外观、后台行为和传输设置。" ]
            Border.create [ Grid.row 1; Border.child (scroll "SettingsContent" body) ]
            Border.create [
                Grid.row 2
                Border.borderBrush Theme.line
                Border.borderThickness (Thickness(0., 1., 0., 0.))
                Border.padding (Thickness(0., 9., 0., 0.))
                Border.child (columns "*,Auto" 8. [
                    caption "保存后应用更改。"
                    button "primary" "保存设置" "应用外观、剪贴板、托盘、传输和配额设置" ApplySettings dispatch
                ])
            ]
        ]
    ]

let private categoriesPage model dispatch =
    let input name label value field id =
        TextBox.create [
            TextBox.name name
            accessible label
            TextBox.text value
            TextBox.onTextChanged (fun text -> dispatch (EditCategoryRule(id, field, text)))
        ]
    let rulePadding = Thickness(9., 7.)
    let ruleColumns = columns "1*,1.35*,2*,28" 7.
    let ruleRow (draft: CategoryRuleDraft) =
        card rulePadding (ruleColumns [
            input "CategoryName" "分类名称" draft.Rule.Name RuleName draft.Id
            input "CategoryExtensions" "扩展名" draft.Rule.Extensions RuleExtensions draft.Id
            columns "*,Auto" 5. [
                input "CategoryDirectory" "保存目录" draft.Rule.Directory RuleDirectory draft.Id
                button "secondary" "浏览" "选择此分类的保存目录" (PickCategoryRuleDirectory draft.Id) dispatch
            ]
            iconButton "DeleteCategoryRule" "删除规则" "从草稿中移除此分类，保存后生效" Icons.trash (RemoveCategoryRule draft.Id) dispatch
        ]) |> View.withKey (draft.Id.ToString("N"))
    let header =
        Border.create [
            Border.borderThickness (Thickness(1., 0., 1., 0.))
            Border.padding (Thickness(rulePadding.Left, 0., rulePadding.Right, 0.))
            Border.child (ruleColumns [
                caption "名称"
                caption "扩展名（逗号分隔）"
                caption "保存目录（可留空）"
            ])
        ]
    let body = stack 7. [
        header
        if model.CategoryRules.IsEmpty then
            Border.create [
                Border.padding (Thickness(0., 18.))
                Border.child (TextBlock.create [
                    TextBlock.text "还没有分类规则。添加规则后，可按扩展名自动选择保存目录。"
                    TextBlock.foreground Theme.muted
                    TextBlock.horizontalAlignment HorizontalAlignment.Center
                ])
            ]
        for draft in model.CategoryRules do
            ruleRow draft
    ]
    Grid.create [
        Grid.maxWidth 720.
        Grid.horizontalAlignment HorizontalAlignment.Stretch
        Grid.rowDefinitions "Auto,*,Auto"
        Grid.rowSpacing 10.
        Grid.children [
            stack 4. [ pageTitle "分类规则"; caption "按列表顺序匹配扩展名，未填写的目录使用默认保存目录。" ]
            Border.create [ Grid.row 1; Border.child (scroll "CategoryRules" body) ]
            Border.create [
                Grid.row 2
                Border.borderBrush Theme.line
                Border.borderThickness (Thickness(0., 1., 0., 0.))
                Border.padding (Thickness(0., 9., 0., 0.))
                Border.child (columns "*,Auto,Auto" 8. [
                    caption "修改和删除仅在保存后生效。"
                    button "secondary" "+ 添加规则" "添加一行分类规则" AddCategoryRule dispatch
                    button "primary" "保存分类规则" "校验并保存全部分类规则" SaveCategories dispatch
                ])
            ]
        ]
    ]

let private framed headingText hint actions body =
    Grid.create [
        Grid.rowDefinitions "Auto,*"
        Grid.rowSpacing 12.
        Grid.children [
            columns "*,Auto" 8. [
                stack 4. [ pageTitle headingText; caption hint ]
                row 6. actions
            ]
            Border.create [ Grid.row 1; Border.child (scroll "" body) ]
        ]
    ]

let page target model dispatch : IView =
    match target with
    | Batch ->
        let destination =
            match model.BatchQueue with
            | Some id -> model.Queues |> List.tryFind (fun queue -> queue.Id = id) |> Option.map _.Name |> Option.defaultValue "默认队列"
            | None -> "默认队列"
        framed $"批量确认（{model.Drafts.Length}）" $"目标队列：{destination}。留空沿用分类或默认目录"
            [ button "quiet" "取消批量添加" "放弃这批任务" CancelBatch dispatch
              button "primary" "确认批量添加" "按各行选项创建任务" ConfirmBatch dispatch ]
            (batch model dispatch)
    | RefreshSource id ->
        framed "更换链接" "保留任务和保存位置"
            [ button "quiet" "返回任务" "放弃更换链接" (Navigate TaskList) dispatch ]
            (replacement id model dispatch)
    | NewQueue ->
        framed "新建队列" "独立启停、排序、计划和完成动作" [] (newQueue model dispatch)
    | Settings -> settingsPage model dispatch :> IView
    | Categories -> categoriesPage model dispatch :> IView
    | TaskList | Tools -> TextBlock.create [] :> IView
