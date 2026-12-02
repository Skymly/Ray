module Ray.App.Panels

open System
open Avalonia
open Avalonia.Controls
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.Types
open Avalonia.Layout
open Avalonia.Media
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

let private request model dispatch =
    let c = model.RequestContext
    let parameter label key value secret =
        field label (TextBox.create [
            TextBox.text value
            if secret then TextBox.passwordChar '●'
            TextBox.onTextChanged (fun text -> dispatch (SetRequestField(key, text)))
        ])
    stack 9. [
        field "文件校验 · SHA-256" (edit "ExpectedSha256" "预期 SHA-256（可选，64 位十六进制）" model.ExpectedSha256 (SetExpectedSha256 >> dispatch))
        title "请求头"
        columns "*,*,*" 10. [ parameter "Cookie" Cookie c.Cookie true; parameter "Referer" Referer c.Referer true; parameter "User-Agent" UserAgent c.UserAgent false ]
        parameter "Authorization" Authorization c.Authorization true
        title "站点与代理凭据"
        columns "*,*" 10. [ parameter "站点 / FTP 用户名" SiteUsername c.Username false; parameter "站点 / FTP 密码" SitePassword c.Password true ]
        columns "*,*,*" 10. [ parameter "代理地址（HTTP/HTTPS）" ProxyUrl c.ProxyUrl false; parameter "代理用户名" ProxyUsername c.ProxyUsername false; parameter "代理密码" ProxyPassword c.ProxyPassword true ]
    ]

let private queues model dispatch =
    let selected = model.Queues |> List.tryFind (fun queue -> Some queue.Id = model.SelectedQueue)
    let input = model.PlanInput
    let date label hint value key =
        field label (edit "" hint value (fun text -> dispatch (SetPlanText(key, text))))
    stack 8. [
        columns "*,Auto" 8. [
            edit "" "新队列的名称" model.QueueName (SetQueueName >> dispatch)
            row 6. [
                button "secondary" "创建队列" "创建并选中新队列" CreateQueue dispatch
                match selected with
                | Some queue ->
                    let label = if queue.IsRunning then "停止队列" else "启动队列"
                    button "secondary" label label ToggleQueue dispatch
                    if queue.IsRunning then button "secondary" "启动等待任务" "立即启动等待中的任务" StartWaitingTasks dispatch
                | None -> ()
            ]
        ]
        match selected with
        | Some queue ->
            columns "*,*,*,Auto" 8. [
                date "开始时间" "开始 yyyy-MM-dd HH:mm" input.Start PlanStart
                date "停止时间" "停止（可选）" input.Stop PlanStop
                date "周期（分钟）" "周期间隔（分钟）" input.RepeatMinutes PlanInterval
                StackPanel.create [
                    StackPanel.verticalAlignment VerticalAlignment.Bottom
                    StackPanel.children [
                        row 6. [
                            button "primary" "保存计划" "保存当前队列的定时计划" SavePlan dispatch
                            if queue.Plan.IsSome then button "quiet" "清除计划" "移除此队列的定时计划" ClearPlan dispatch
                        ]
                    ]
                ]
            ]
            check "每个周期重新下载已完成的 HTTP/HLS 任务" input.RedownloadCompleted (SetPlanRedownload >> dispatch)
            caption "计划使用本地时间，在 Ray 运行时触发。重新下载会保留原文件。"
        | None -> caption "在上方选择任务队列，即可设置计划、调整顺序或启停队列。"
    ]

let private categories model dispatch =
    stack 8. [
        TextBox.create [
            TextBox.name "CategoryRules"
            TextBox.placeHolderText "分类规则"
            TextBox.acceptsReturn true
            TextBox.minHeight 66.
            TextBox.fontFamily Theme.mono
            TextBox.text model.CategoryRulesText
            TextBox.onTextChanged (SetCategoryRules >> dispatch)
        ]
        button "primary" "保存分类规则" "按输入顺序匹配文件扩展名" SaveCategories dispatch
    ]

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

let private settings model dispatch =
    let input label id hint value message = field label (edit id hint value (message >> dispatch))
    let quota = model.Quota
    columns "1.05*,1.25*,1.2*" 16. [
        stack 6. [
            title "常规与剪贴板"
            check "自动监测 Windows 剪贴板下载链接" model.ClipboardEnabled (SetClipboardEnabled >> dispatch)
        ]
        stack 6. [
            title "传输性能"
            columns "*,*" 6. [
                input "同时下载" "同时下载" "个任务" model.ConcurrentText SetConcurrentText
                input "每任务连接" "每任务连接" "HTTP 分块数" model.ConnText SetConnText
            ]
            input "速度上限（KB/s）" "速度上限" "留空不限速" model.LimitText SetLimitText
            button "primary" "保存设置" "应用传输性能设置" ApplySettings dispatch
        ]
        stack 6. [
            title "周期流量配额"
            columns "*,*" 6. [
                input "配额（MiB）" "周期配额" "留空关闭" model.QuotaLimitText SetQuotaLimit
                input "周期（分钟）" "配额周期" "可填小数" model.QuotaPeriodText SetQuotaPeriod
            ]
            if quota.LimitBytes > 0L then
                caption $"已用 {Format.bytes quota.UsedBytes} / {Format.bytes quota.LimitBytes}"
                ProgressBar.create [ ProgressBar.maximum (float quota.LimitBytes); ProgressBar.value (float quota.UsedBytes) ]
                let reset = quota.PeriodStarted.AddSeconds(float quota.PeriodSeconds).ToLocalTime().ToString("MM-dd HH:mm:ss")
                caption $"下次重置 {reset}"
            else caption "配额未启用"
            button "secondary" "保存配额" "应用本周期的流量上限" SaveQuota dispatch
        ]
    ]

let drawer panel model dispatch =
    let label, hint, (body: IView) =
        match panel with
        | Queues -> "队列管理", "选择队列可调整运行计划", queues model dispatch
        | Request -> "请求参数", "用于本次单个 HTTP、HLS 或 FTP 任务", request model dispatch
        | Categories -> "分类规则", "每行填写 名称 | 扩展名（逗号分隔）| 目录，按顺序匹配", categories model dispatch
        | Batch -> "批量确认", $"共 {model.Drafts.Length} 项，留空沿用分类或默认目录", batch model dispatch
        | Settings -> "设置", "配置剪贴板、传输性能与流量配额", settings model dispatch
    let close = if panel = Batch then CancelBatch else TogglePanel panel
    card (Thickness(12., 7.)) (Grid.create [
        Grid.rowDefinitions "Auto,*"
        Grid.rowSpacing 5.
        Grid.children [
            columns "*,Auto" 8. [
                row 10. [ title label; caption hint ]
                row 6. [
                    if panel = Batch then button "primary" "确认批量添加" "按各行选项创建任务" ConfirmBatch dispatch
                    button "small" "关闭" "关闭面板（Esc）" close dispatch
                ]
            ]
            ScrollViewer.create [
                Grid.row 1
                ScrollViewer.horizontalScrollBarVisibility Primitives.ScrollBarVisibility.Disabled
                ScrollViewer.content body
            ]
        ]
    ])
