module Ray.App.Main

open System
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.Shapes
open Avalonia.FuncUI
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.Types
open Avalonia.Input
open Avalonia.Layout
open Avalonia.Media
open Ray.Core
open Ray.App.UiComponents
open Ray.App.Workspace

let private rayMark = StreamGeometry.Parse("M15,1 L3,14 L10,14 L8,23 L21,9 L14,9 Z")

let private header model dispatch =
    let nav label tip panel =
        button (if model.OpenPanel = Some panel then "selected" else "nav") label tip (TogglePanel panel) dispatch
    columns "*,Auto" 12. [
        row 9. [
            Border.create [
                Border.width 30.; Border.height 30.; Border.cornerRadius 8.
                Border.background Theme.accent
                Border.child (PathIcon.create [
                    PathIcon.data rayMark; PathIcon.width 17.; PathIcon.height 21.
                    PathIcon.foreground Theme.canvas
                ])
            ]
            TextBlock.create [
                TextBlock.text "Ray"; TextBlock.fontSize 20.; TextBlock.fontWeight FontWeight.Bold
                TextBlock.verticalAlignment VerticalAlignment.Center
            ]
            pill version Theme.muted Theme.hover
        ]
        row 3. [
            nav "队列管理" "管理下载队列与定时计划" Queues
            button (if model.ToolsOpen then "selected" else "nav") "下载工具" "打开站点抓取、ZIP 预览和下载后扫描" OpenTools dispatch
            nav "请求参数" "设置校验、请求头和凭据" Request
            nav "分类规则" "按扩展名分配保存目录" Categories
            if not model.Drafts.IsEmpty then nav "批量确认" "返回待确认的任务" Batch
            nav "设置" "剪贴板、传输与流量配额" Settings
        ]
    ]

let private composer model dispatch =
    let choices = None :: (model.Queues |> List.map (fun q -> Some q.Id))
    let directory = columns "*,Auto,Auto" 5. [
        edit "SaveDirectory" "留空：使用分类目录或全局默认目录" model.SaveDir (SetSaveDir >> dispatch)
        button "secondary" "浏览" "选择本次保存目录" PickFolder dispatch
        button "quiet" "设为默认" "将当前目录保存为全局默认目录" MakeDefaultDirectory dispatch
    ]
    let fileName = edit "DownloadFileName" "留空使用建议名称" model.FileName (SetFileName >> dispatch)
    let queue = ComboBox.create [
        ComboBox.name "QueueSelector"
        ComboBox.dataItems ("全部队列（添加到默认队列）" :: (model.Queues |> List.map (fun q -> q.Name + if q.IsRunning then "（已启动）" else "（已停止）")))
        ComboBox.selectedIndex (choices |> List.tryFindIndex ((=) model.SelectedQueue) |> Option.defaultValue 0)
        ComboBox.onSelectedIndexChanged (SelectQueueIndex >> dispatch)
    ]
    let category = Panels.categoryPicker "CategorySelector" model model.Category (SelectCategory >> dispatch)
    card (Thickness(12., 9.)) (stack 7. [
        columns "*,Auto" 8. [
            TextBox.create [
                TextBox.name "DownloadUrl"
                TextBox.text model.Url
                TextBox.placeHolderText "粘贴 HTTP / m3u8 / magnet 链接，或拖入种子文件"
                TextBox.tip "输入下载链接（Ctrl+L），按 Enter 添加"
                TextBox.onTextChanged (SetUrl >> dispatch)
                TextBox.onKeyDown (fun e ->
                    if e.Key = Key.Enter then
                        e.Handled <- true
                        dispatch (Add false))
            ]
            row 6. [
                button "quiet" "粘贴" "从剪贴板导入链接" Paste dispatch
                button "quiet" "种子" "选择本地 .torrent 文件" PickTorrent dispatch
                button "secondary" "仅添加" "加入队列并等待启动" (Add true) dispatch
                button "primary" "添加" "添加并开始下载（Enter）" (Add false) dispatch
            ]
        ]
        if model.CompactComposer then
            columns "52,2*,52,*" 8. [caption "保存到"; directory; caption "文件名"; fileName]
            columns "52,2*,52,*" 8. [caption "任务队列"; queue; caption "文件类别"; category]
        else
            columns "2.65*,1.05*,1.40*,0.85*" 10. [
                field "保存到" directory; field "文件名" fileName; field "任务队列" queue; field "文件类别" category
            ]
    ])

let private toolbar model dispatch =
    let quiet = if model.CompactComposer then "small" else "quiet"
    let filter label group = button (if model.Filter = group then "selected" else quiet) label label (SetFilter group) dispatch
    let facets = [ ""; "HTTP"; "FTP"; "HLS"; "BT"; for rule in model.Categories do "分类 · " + rule.Name ]
    columns "Auto,*,Auto,Auto,Auto" 5. [
        row 2. [filter "全部" All; filter "进行中" Active; filter "已完成" Done]
        TextBox.create [
            TextBox.name "TaskSearch"
            TextBox.placeHolderText "搜索文件名、链接或分类"
            TextBox.minWidth 64.
            TextBox.text model.Search
            TextBox.onTextChanged (SetSearch >> dispatch)
        ]
        ComboBox.create [
            ComboBox.name "TaskSort"
            ComboBox.tip "任务排序"
            ComboBox.width 103.
            ComboBox.dataItems [if model.SelectedQueue.IsSome then "队列顺序" else "默认排序"; "最新添加"; "文件名称"; "完成进度"; "当前速度"; "文件大小"]
            ComboBox.selectedIndex model.SortIndex
            ComboBox.onSelectedIndexChanged (SetSort >> dispatch)
        ]
        ComboBox.create [
            ComboBox.name "TaskFacet"
            ComboBox.tip "按协议或分类筛选"
            ComboBox.width 110.
            ComboBox.dataItems ("全部类型" :: List.tail facets)
            ComboBox.selectedIndex (facets |> List.tryFindIndex ((=) model.Facet) |> Option.defaultValue 0)
            ComboBox.onSelectedIndexChanged (fun i -> List.tryItem i facets |> Option.iter (SelectFacet >> dispatch))
        ]
        row 4. [
            button quiet "全部暂停" "暂停所有任务" PauseAll dispatch
            button quiet "全部继续" "继续可恢复的任务" ResumeAll dispatch
            button quiet "清除已完成" "从列表清除已完成的任务" ClearCompleted dispatch
        ]
    ]

let private visibleTasks model =
    let ordered =
        match model.SelectedQueue with
        | None -> List.rev model.Tasks
        | Some _ ->
            let byId = model.Tasks |> List.map (fun t -> t.Id, t) |> Map.ofList
            model.QueueOrder |> List.choose byId.TryFind
    let query = model.Search.Trim()
    let matches (value: string) = value.Contains(query, StringComparison.OrdinalIgnoreCase)
    ordered |> List.filter (fun t ->
        (match model.Filter with
         | All -> true
         | Active -> t.State <> Completed && t.State <> Canceled
         | Done -> t.State = Completed)
        && (model.Facet = "" || Format.protocol t.Protocol = model.Facet ||
            model.TaskCategories.TryFind t.Id |> Option.exists (fun name -> "分类 · " + name = model.Facet))
        && (query = "" || matches t.FileName || matches t.Url || model.TaskCategories.TryFind t.Id |> Option.exists matches))
    |> fun matches ->
        match model.SortIndex with
        | 1 -> List.sortByDescending _.CreatedAt matches
        | 2 -> matches |> List.sortWith (fun a b -> StringComparer.OrdinalIgnoreCase.Compare(a.FileName, b.FileName))
        | 3 -> matches |> List.sortByDescending (fun t -> Progress.percent t.Progress)
        | 4 -> matches |> List.sortByDescending _.Progress.BytesPerSecond
        | 5 -> matches |> List.sortByDescending _.Progress.Total
        | _ -> matches

let private emptyList model =
    Border.create [
        Border.verticalAlignment VerticalAlignment.Center
        Border.horizontalAlignment HorizontalAlignment.Center
        Border.child (card (Thickness(28., 14.)) (stack 4. [
            title (if model.Tasks.IsEmpty then "还没有下载任务" else "没有匹配的任务")
            caption (if model.Tasks.IsEmpty then "按 Ctrl+L 输入链接，或将 .torrent 文件拖入窗口。" else "试试其他关键词、筛选条件或任务队列。")
        ]))
    ]

let private banner message error dispatch =
    Border.create [
        Border.cornerRadius 5.
        Border.padding (Thickness(10., 2.))
        Border.background (if error then Theme.redTint else Theme.blueTint)
        Border.child (columns "*,Auto" 8. [
            TextBlock.create [
                TextBlock.text message
                TextBlock.tip message
                TextBlock.maxLines 2
                TextBlock.textTrimming TextTrimming.CharacterEllipsis
                TextBlock.textWrapping TextWrapping.Wrap
                TextBlock.verticalAlignment VerticalAlignment.Center
                TextBlock.foreground (if error then Theme.red else Theme.blue)
            ]
            button "small" "关闭提示" "关闭这条消息" ClearStatus dispatch
        ])
    ]

let private sparkline samples =
    let peak = samples |> List.fold max 1L |> float
    let points = Points()
    for i, sample in samples |> List.rev |> List.indexed do
        points.Add(Point(float (30 - samples.Length + i) * 2.4, 16. - 14. * float sample / peak))
    Polyline.create [
        Polyline.name "SpeedTrend"
        Polyline.width 72.; Polyline.height 18.
        Polyline.stroke Theme.blue; Polyline.strokeThickness 1.6
        Polyline.points points
        Polyline.tip "最近 30 秒总下载速度"
    ]

let private statusBar model dispatch =
    let active = model.Tasks |> List.filter (fun t -> t.State = Running)
    let queued = model.Tasks |> List.filter (fun t -> t.State = Queued)
    let speed = active |> List.sumBy _.Progress.BytesPerSecond
    Border.create [
        Border.borderThickness (Thickness(0., 1., 0., 0.))
        Border.borderBrush Theme.line
        Border.padding (Thickness(16., 5.))
        Border.child (columns "*,Auto" 10. [
            row 12. [
                caption $"下载中 {active.Length}"
                caption $"排队 {queued.Length}"
                caption $"总计 {model.Tasks.Length}"
                button "small" (if model.ClipboardEnabled then "剪贴板监测" else "剪贴板关") "打开剪贴板设置" ShowSettings dispatch
                if model.Quota.LimitBytes > 0L then button "selected" $"配额 {Format.bytes model.Quota.UsedBytes} / {Format.bytes model.Quota.LimitBytes}" "打开配额设置" ShowSettings dispatch
                match model.AppliedLimit with
                | Some limit -> button "selected" $"限速 {Format.speed limit}" "打开限速设置" ShowSettings dispatch
                | None -> ()
            ]
            row 6. [
                sparkline model.SpeedSamples
                caption "总速度"
                TextBlock.create [ TextBlock.text (Format.speed speed); TextBlock.foreground Theme.blue; TextBlock.fontFamily Theme.mono ]
            ]
        ])
    ]

let private dropOverlay () =
    Grid.create [
        Grid.rowSpan 4
        Grid.isHitTestVisible false
        Grid.background Theme.dropTint
        Grid.margin 6.
        Grid.children [
            Rectangle.create [
                Rectangle.radiusX 10.; Rectangle.radiusY 10.
                Rectangle.classes ["drop-outline"]
                Rectangle.stroke Theme.blue; Rectangle.strokeThickness 2.
            ]
            Border.create [
                Border.verticalAlignment VerticalAlignment.Center
                Border.horizontalAlignment HorizontalAlignment.Center
                Border.child (card (Thickness(24., 14.)) (title "松开以添加链接或种子文件"))
            ]
        ]
    ]

let view model dispatch =
    let tasks = visibleTasks model
    let bodyRows = RowDefinitions.Parse("Auto,Auto,Auto,*")
    // Share the available height with the list at short window sizes.
    if model.OpenPanel.IsSome then
        bodyRows[0].Height <- GridLength(0.85, GridUnitType.Star)
        bodyRows[0].MaxHeight <- 238.
    Grid.create [
        Grid.rowDefinitions "50,Auto,*,Auto"
        Grid.background Theme.canvas
        Grid.children [
            Border.create [ Border.margin (Thickness(16., 0.)); Border.child (header model dispatch) ]
            Border.create [ Grid.row 1; Border.margin (Thickness(16., 0.)); Border.child (composer model dispatch) ]
            Grid.create [
                Grid.row 2; Grid.margin (Thickness(16., 7., 16., 6.))
                Grid.rowDefinitions bodyRows
                Grid.children [
                    match model.OpenPanel with
                    | Some panel -> Panels.drawer panel model dispatch
                    | None -> ()
                    match model.Status with
                    | Some message -> Border.create [ Grid.row 1; Border.margin (Thickness(0., 3.)); Border.child (banner message model.StatusError dispatch) ]
                    | None -> ()
                    Border.create [ Grid.row 2; Border.padding (Thickness(0., 5., 0., 8.)); Border.child (toolbar model dispatch) ]
                    Border.create [
                        Grid.row 3
                        Border.child (
                            if tasks.IsEmpty then emptyList model :> IView
                            else (ScrollViewer.create [
                                ScrollViewer.horizontalScrollBarVisibility Primitives.ScrollBarVisibility.Disabled
                                ScrollViewer.content (stack 6. [
                                    for task in tasks do
                                        TaskCard.view model dispatch task |> View.withKey (TaskId.toString task.Id)
                                ])
                            ] :> IView))
                    ]
                ]
            ]
            Border.create [ Grid.row 3; Border.child (statusBar model dispatch) ]
            if model.Dragging then dropOverlay ()
        ]
    ]
