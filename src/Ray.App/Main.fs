module Ray.App.Main

open System
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.Chrome
open Avalonia.Controls.Shapes
open Avalonia.FuncUI
open Avalonia.FuncUI.Builder
open Avalonia.FuncUI.DSL
open Avalonia.FuncUI.Types
open Avalonia.Input
open Avalonia.Layout
open Avalonia.Media
open Ray.Core
open Ray.Engine
open Ray.App.UiComponents
open Ray.App.Workspace

let private titleBarRole<'t> : IAttr<'t> =
    AttrBuilder<'t>.CreateProperty<WindowDecorationsElementRole>(WindowDecorationProperties.ElementRoleProperty, WindowDecorationsElementRole.TitleBar, ValueNone)

// Keep the form's scroll extent from sizing the star row during an unbounded measure.
type private ProportionalFrame() =
    inherit Decorator()
    let maxContentHeight = 320.
    override this.MeasureOverride(availableSize) =
        if isNull this.Child then Size()
        else
            let width = if Double.IsInfinity availableSize.Width then this.Child.DesiredSize.Width else availableSize.Width
            let height = if Double.IsInfinity availableSize.Height then maxContentHeight else min availableSize.Height maxContentHeight
            this.Child.Measure(Size(width, height))
            if Double.IsInfinity availableSize.Height then Size(this.Child.DesiredSize.Width, 0.)
            else Size(this.Child.DesiredSize.Width, min this.Child.DesiredSize.Height maxContentHeight)
    override this.ArrangeOverride(finalSize) =
        if not (isNull this.Child) then
            let height = min finalSize.Height maxContentHeight
            let size = Size(finalSize.Width, height)
            this.Child.Measure(size)
            this.Child.Arrange(Rect(0., 0., size.Width, size.Height))
        finalSize

let private matchesFilter filter (task: TaskInfo) =
    match filter with
    | All -> true
    | Active -> task.State <> Completed && task.State <> Canceled
    | Done -> task.State = Completed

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
        matchesFilter model.Filter t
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

let private nav name (label: string) (tip: string) geometry selected (accessory: IView option) msg dispatch =
    Button.create [
        Button.name name
        accessible label
        Button.tip tip
        Button.classes ["sidebar"; if selected then "selected" else "nav"]
        Button.content (columns "Auto,*,Auto" 8. [
            Border.create [ Border.verticalAlignment VerticalAlignment.Center; Border.child (Icons.view 15. geometry) ]
            TextBlock.create [
                TextBlock.text label
                TextBlock.textTrimming TextTrimming.CharacterEllipsis
                TextBlock.verticalAlignment VerticalAlignment.Center
            ]
            match accessory with
            | Some endCap -> endCap
            | None -> ()
        ])
        Button.onClick ((fun _ -> dispatch msg), SubPatchOptions.OnChangeOf (box msg))
    ]

let private brand () =
    row 9. [
        Border.create [
            Border.width 27.
            Border.height 27.
            Border.cornerRadius 8.
            Border.background Theme.blueTint
            Border.child (Border.create [
                Border.horizontalAlignment HorizontalAlignment.Center
                Border.verticalAlignment VerticalAlignment.Center
                Border.child (PathIcon.create [
                    PathIcon.data Icons.ray
                    PathIcon.width 15.
                    PathIcon.height 18.
                    PathIcon.foreground Theme.blue
                    PathIcon.isHitTestVisible false
                ])
            ])
        ]
        TextBlock.create [
            TextBlock.text "Ray"
            TextBlock.fontSize 21.
            TextBlock.fontWeight FontWeight.Bold
            TextBlock.fontFamily Theme.brandFont
            TextBlock.verticalAlignment VerticalAlignment.Center
        ]
        pill $"v{version}" Theme.muted Theme.hover
    ]

let private filterCount model group =
    model.Tasks |> List.filter (matchesFilter group) |> List.length

let private sidebar model dispatch =
    let filterNav name label group geometry =
        let selected = model.Page = TaskList && model.SelectedQueue.IsNone && model.Filter = group
        nav name label label geometry selected (Some (pill (string (filterCount model group)) Theme.muted Theme.hover)) (SetFilter group) dispatch
    let queueButton (queue: DownloadQueue) =
        let selected = model.Page = TaskList && model.SelectedQueue = Some queue.Id
        let state = if queue.IsRunning then "运行中" else "已停止"
        nav ("QueueNav" + queue.Id.ToString("N")) queue.Name $"{queue.Name} · {state}" Icons.folder selected
            (Some (dot (if queue.IsRunning then Theme.green else Theme.amber))) (SelectQueue queue.Id) dispatch
        |> View.withKey ("queue-" + queue.Id.ToString("N"))
    Border.create [
        Border.background Theme.sidebar
        Border.borderBrush Theme.line
        Border.borderThickness (Thickness(0., 0., 1., 0.))
        Border.child (Grid.create [
            Grid.rowDefinitions "Auto,Auto,*,Auto"
            Grid.rowSpacing 8.
            Grid.margin (Thickness(10., 12.))
            Grid.children [
                stack 7. [
                    caption "任务视图"
                    filterNav "ViewAll" "全部" All Icons.all
                    filterNav "ViewActive" "进行中" Active Icons.download
                    filterNav "ViewDone" "已完成" Done Icons.check
                ]
                Border.create [ Grid.row 1; Border.child (caption "任务队列") ]
                Border.create [
                    Grid.row 2
                    Border.child (scroll "QueueNavList" (stack 5. [
                        for queue in model.Queues do queueButton queue
                        (nav "NewQueue" "新建队列" "创建新的任务队列" Icons.plus (model.Page = NewQueue) None (Navigate NewQueue) dispatch)
                        |> View.withKey "new-queue-nav"
                    ]))
                ]
                Border.create [
                    Grid.row 3
                    Border.child (stack 5. [
                        nav "NavTools" "下载工具" "站点抓取、ZIP 目录预览和下载后扫描" Icons.tools (model.Page = Tools) None OpenTools dispatch
                        nav "NavCategories" "分类规则" "按扩展名分配保存目录" Icons.rules (model.Page = Categories) None (Navigate Categories) dispatch
                        nav "NavSettings" "设置" "剪贴板、传输与流量配额" Icons.settings (model.Page = Settings) None (Navigate Settings) dispatch
                        if not model.Drafts.IsEmpty then
                            nav "NavBatch" "批量确认" "返回待确认的任务" Icons.batch (model.Page = Batch)
                                (Some (pill (string model.Drafts.Length) Theme.blue Theme.blueTint)) (Navigate Batch) dispatch
                    ])
                ]
            ]
        ])
    ]

let private targetQueueName model =
    match model.TargetQueue with
    | Some id -> model.Queues |> List.tryFind (fun q -> q.Id = id) |> Option.map _.Name |> Option.defaultValue "默认队列"
    | None -> "默认队列"

let private composer model dispatch =
    let target = targetQueueName model
    card (Thickness(10., 7.)) (columns "*,Auto,Auto,Auto,Auto,Auto" 6. [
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
        button "quiet" "粘贴" "从剪贴板导入链接" Paste dispatch
        button "quiet" "种子" "选择本地 .torrent 文件" PickTorrent dispatch
        Button.create [
            Button.name "ComposerOptions"
            accessible "更多选项"
            Button.classes [if model.MoreOptions then "selected" else "quiet"]
            Button.tip "显示或隐藏保存位置、队列和请求参数"
            Button.content (row 4. [ TextBlock.create [ TextBlock.text "更多选项"; TextBlock.verticalAlignment VerticalAlignment.Center ]; Icons.view 12. Icons.chevron ])
            Button.onClick ((fun _ -> dispatch ToggleMoreOptions), SubPatchOptions.OnChangeOf (box ToggleMoreOptions))
        ]
        button "secondary" "仅添加" $"加入 {target} 并等待启动" (Add true) dispatch
        button "primary" "添加" $"添加到 {target} 并开始下载（Enter）" (Add false) dispatch
    ])

let private advanced model dispatch =
    let customQueues = targetQueues model.Queues
    let choices = None :: (customQueues |> List.map (fun q -> Some q.Id))
    let directory = columns "*,Auto,Auto" 5. [
        edit "SaveDirectory" "留空：使用分类目录或全局默认目录" model.SaveDir (SetSaveDir >> dispatch)
        button "secondary" "浏览" "选择本次保存目录" PickFolder dispatch
        button "quiet" "设为默认" "将当前目录保存为全局默认目录" MakeDefaultDirectory dispatch
    ]
    let queue =
        (ComboBox.create [
            ComboBox.name "QueueSelector"
            ComboBox.dataItems ("默认队列" :: (customQueues |> List.map _.Name))
            ComboBox.selectedIndex (choices |> List.tryFindIndex ((=) model.TargetQueue) |> Option.defaultValue 0)
            ComboBox.onSelectedIndexChanged (SelectQueueIndex >> dispatch)
        ]) |> View.withKey ("queue-selector-" + String.concat "-" [for q in customQueues do q.Id.ToString("N") + q.Name])
    let fields = stack 9. [
        columns "1.55*,*" 10. [
            field "保存目录" directory
            field "文件名" (edit "DownloadFileName" "留空使用建议名称" model.FileName (SetFileName >> dispatch))
        ]
        columns "*,*,Auto" 10. [
            field "目标队列" queue
            field "文件类别" (Panels.categoryPicker "CategorySelector" model model.Category (SelectCategory >> dispatch))
            Border.create [
                Border.verticalAlignment VerticalAlignment.Bottom
                Border.child (Button.create [
                    Button.name "RequestOptions"
                    accessible "请求参数"
                    Button.classes [if model.RequestOptions then "selected" else "secondary"]
                    Button.content "请求参数"
                    Button.tip "设置本次单个 HTTP、HLS 或 FTP 任务的校验、请求头和凭据"
                    Button.onClick ((fun _ -> dispatch ToggleRequestOptions), SubPatchOptions.OnChangeOf (box ToggleRequestOptions))
                ])
            ]
        ]
        if model.RequestOptions then Panels.request model dispatch
    ]
    card (Thickness(12., 9.)) (View.createGeneric<ProportionalFrame> [
        Decorator.child (ScrollViewer.create [
            ScrollViewer.name "AdvancedOptions"
            ScrollViewer.horizontalScrollBarVisibility Primitives.ScrollBarVisibility.Disabled
            ScrollViewer.verticalScrollBarVisibility Primitives.ScrollBarVisibility.Auto
            ScrollViewer.verticalAlignment VerticalAlignment.Stretch
            ScrollViewer.content fields
        ])
    ])

let private toolbar model dispatch =
    let inQueue = model.SelectedQueue.IsSome
    let facets = [ ""; "HTTP"; "FTP"; "HLS"; "BT"; for rule in model.Categories do "分类 · " + rule.Name ]
    columns "*,106,111,Auto,Auto" 8. [
        TextBox.create [
            TextBox.name "TaskSearch"
            TextBox.placeHolderText "搜索文件名、链接或分类"
            TextBox.text model.Search
            TextBox.onTextChanged (SetSearch >> dispatch)
        ]
        (ComboBox.create [
            ComboBox.name "TaskSort"
            ComboBox.tip "任务排序"
            ComboBox.dataItems [(if inQueue then "队列顺序" else "默认排序"); "最新添加"; "文件名称"; "完成进度"; "当前速度"; "文件大小"]
            ComboBox.selectedIndex model.SortIndex
            ComboBox.onSelectedIndexChanged (SetSort >> dispatch)
        ]) |> View.withKey (if inQueue then "sort-queue" else "sort-all")
        ComboBox.create [
            ComboBox.name "TaskFacet"
            ComboBox.tip "按协议或分类筛选"
            ComboBox.dataItems ("全部类型" :: List.tail facets)
            ComboBox.selectedIndex (facets |> List.tryFindIndex ((=) model.Facet) |> Option.defaultValue 0)
            ComboBox.onSelectedIndexChanged (fun i -> List.tryItem i facets |> Option.iter (SelectFacet >> dispatch))
        ]
        Border.create [ Border.width 1.; Border.height 20.; Border.background Theme.line; Border.verticalAlignment VerticalAlignment.Center ]
        row 4. [
            iconButton "PauseAll" "全部暂停" "暂停所有任务" Icons.pause PauseAll dispatch
            iconButton "ResumeAll" "全部继续" "继续可恢复的任务" Icons.play ResumeAll dispatch
            iconButton "ClearCompleted" "清除已完成" "从列表清除已完成的任务" Icons.trash ClearCompleted dispatch
        ]
    ]

let private emptyList model dispatch =
    let emptyQueue = model.SelectedQueue.IsSome && model.QueueOrder.IsEmpty
    let filtered = not model.Tasks.IsEmpty && not emptyQueue
    Border.create [
        Border.verticalAlignment VerticalAlignment.Center
        Border.horizontalAlignment HorizontalAlignment.Center
        Border.child (stack 10. [
            Border.create [
                Border.horizontalAlignment HorizontalAlignment.Center
                Border.width 60.
                Border.height 60.
                Border.cornerRadius 18.
                Border.background Theme.blueTint
                Border.child (Border.create [
                    Border.horizontalAlignment HorizontalAlignment.Center
                    Border.verticalAlignment VerticalAlignment.Center
                    Border.child (PathIcon.create [ PathIcon.data Icons.download; PathIcon.width 29.; PathIcon.height 29.; PathIcon.foreground Theme.blue ])
                ])
            ]
            TextBlock.create [
                TextBlock.horizontalAlignment HorizontalAlignment.Center
                TextBlock.text (if filtered then "没有匹配的任务" else "还没有下载任务")
                TextBlock.fontSize 21.
                TextBlock.fontWeight FontWeight.SemiBold
            ]
            TextBlock.create [
                TextBlock.horizontalAlignment HorizontalAlignment.Center
                TextBlock.textAlignment TextAlignment.Center
                TextBlock.textWrapping TextWrapping.Wrap
                TextBlock.foreground Theme.muted
                TextBlock.text (if filtered then "试试其他关键词、筛选条件或任务队列。" else "按 Ctrl+L 输入链接，或将 .torrent 文件拖入窗口。")
            ]
            if not filtered then
                Border.create [
                    Border.horizontalAlignment HorizontalAlignment.Center
                    Border.child (row 8. [
                        button "secondary" "粘贴链接" "从剪贴板导入链接" Paste dispatch
                        button "secondary" "导入种子" "选择本地 .torrent 文件" PickTorrent dispatch
                    ])
                ]
        ])
    ]

let private taskPage model dispatch =
    let tasks = visibleTasks model
    let queue = model.Queues |> List.tryFind (fun q -> Some q.Id = model.SelectedQueue)
    let heading =
        match queue, model.Filter with
        | Some q, _ -> q.Name
        | None, All -> "下载任务"
        | None, Active -> "进行中的任务"
        | None, Done -> "已完成的任务"
    Grid.create [
        Grid.rowDefinitions "Auto,Auto,*"
        Grid.rowSpacing 10.
        Grid.children [
            pageTitle heading
            Border.create [ Grid.row 1; Border.child (composer model dispatch) ]
            Border.create [
                Grid.row 2
                Border.child (Grid.create [
                    Grid.rowDefinitions [
                        if model.MoreOptions && model.RequestOptions then
                            RowDefinition.create(RowHeight.Star 1.2, maxHeight = 340.)
                        else RowDefinition.create RowHeight.Auto
                        RowDefinition.create (RowHeight.Star 1.)
                    ]
                    Grid.rowSpacing (if model.MoreOptions then 10. else 0.)
                    Grid.children [
                        Border.create [
                            Border.isVisible model.MoreOptions
                            Border.child (if model.MoreOptions then (advanced model dispatch :> IView) else (Border.create [] :> IView))
                        ]
                        Border.create [
                            Grid.row 1
                            Border.child (scroll "TaskWorkspace" (Grid.create [
                                Grid.rowDefinitions "Auto,Auto,*"
                                Grid.children [
                                    Border.create [
                                        Border.isVisible queue.IsSome
                                        Border.margin (Thickness(0., 0., 0., 8.))
                                        Border.child (match queue with
                                                      | Some q -> (Panels.queueBar q model dispatch :> IView)
                                                      | None -> (Border.create [] :> IView))
                                    ]
                                    Border.create [ Grid.row 1; Border.margin (Thickness(0., 0., 0., 8.)); Border.child (toolbar model dispatch) ]
                                    Border.create [
                                        Grid.row 2
                                        Border.child (
                                            if tasks.IsEmpty then (emptyList model dispatch :> IView)
                                            else (stack 7. [
                                                for task in tasks do
                                                    TaskCard.view model dispatch task |> View.withKey (TaskId.toString task.Id)
                                            ] :> IView))
                                    ]
                                ]
                            ]))
                        ]
                    ]
                ])
            ]
        ]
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

let private sparkline speed samples =
    let points = Points()
    let stroke, thickness =
        if speed <= 0L then
            points.Add(Point(0., 16.))
            points.Add(Point(72., 16.))
            Theme.line, 1.
        else
            let peak = samples |> List.fold max 1L |> float
            for i, sample in samples |> List.rev |> List.indexed do
                points.Add(Point(float (30 - samples.Length + i) * 2.4, 16. - 14. * float sample / peak))
            Theme.blue, 1.6
    Border.create [
        Border.width 72.
        Border.height 18.
        Border.tip "最近 30 秒总下载速度"
        Border.child (Polyline.create [
            Polyline.name "SpeedTrend"
            Polyline.width 72.
            Polyline.height 18.
            Polyline.stroke stroke
            Polyline.strokeThickness thickness
            Polyline.points points
        ])
    ]


let private statusBar model dispatch =
    let active = model.Tasks |> List.filter (fun t -> t.State = Running)
    let queued = model.Tasks |> List.filter (fun t -> t.State = Queued)
    let speed = active |> List.sumBy _.Progress.BytesPerSecond
    let count label tasks ink =
        row 5. [ dot (if List.isEmpty tasks then Theme.muted else ink); caption $"{label} {List.length tasks}" ]
    Border.create [
        Border.borderThickness (Thickness(0., 1., 0., 0.))
        Border.borderBrush Theme.line
        Border.padding (Thickness(16., 5.))
        Border.child (columns "*,Auto" 10. [
            row 12. [
                count "下载中" active Theme.blue
                count "排队" queued Theme.amber
                caption $"总计 {model.Tasks.Length}"
                Button.create [
                    Button.name "ClipboardStatus"
                    accessible (if model.ClipboardEnabled then "剪贴板开" else "剪贴板关")
                    Button.classes ["chip"; if model.ClipboardEnabled then "selected"]
                    Button.content (if model.ClipboardEnabled then "剪贴板开" else "剪贴板关")
                    Button.tip "点击切换剪贴板监测"
                    Button.onClick ((fun _ -> dispatch ToggleClipboard), SubPatchOptions.OnChangeOf (box ToggleClipboard))
                ]
                if model.Quota.LimitBytes > 0L then button "selected" $"配额 {Format.bytes model.Quota.UsedBytes} / {Format.bytes model.Quota.LimitBytes}" "打开配额设置" ShowSettings dispatch
                match model.AppliedLimit with
                | Some limit -> button "selected" $"限速 {Format.speed limit}" "打开限速设置" ShowSettings dispatch
                | None -> ()
            ]
            row 6. [
                sparkline speed model.SpeedSamples
                caption "总速度"
                TextBlock.create [ TextBlock.text (Format.speed speed); TextBlock.foreground Theme.blue; TextBlock.fontFamily Theme.mono ]
            ]
        ])
    ]

let private dropOverlay () =
    Grid.create [
        Grid.rowSpan 3
        Grid.columnSpan 2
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

let private pageKey page =
    match page with
    | TaskList -> "tasks"
    | Tools -> "tools-page"
    | Settings -> "settings"
    | Categories -> "categories"
    | Batch -> "batch"
    | NewQueue -> "new-queue"
    | RefreshSource id -> "refresh-" + TaskId.toString id

let view (tools: DownloadToolsView) model dispatch =
    let workspaceBody =
        Grid.create [
            Grid.children [
                yield
                    ContentControl.create [
                        ContentControl.name "DownloadToolsHost"
                        ContentControl.isVisible (model.Page = Tools)
                        ContentControl.content (box tools)
                    ] |> View.withKey "tools"
                if model.Page <> Tools then
                    yield
                        Border.create [
                            Border.child (match model.Page with
                                          | TaskList -> (taskPage model dispatch :> IView)
                                          | page -> Panels.page page model dispatch)
                        ] |> View.withKey (pageKey model.Page)
            ]
        ]
    Grid.create [
        Grid.rowDefinitions "42,*,Auto"
        Grid.columnDefinitions "208,*"
        Grid.background Theme.canvas
        Grid.children [
            Border.create [
                Grid.columnSpan 2
                Border.background Brushes.Transparent
                titleBarRole
            ]
            Border.create [
                Grid.column 0
                Border.background Theme.sidebar
                Border.padding (Thickness(14., 0., 0., 0.))
                titleBarRole
                Border.child (brand ())
            ]
            Border.create [ Grid.row 1; Grid.column 0; Border.child (sidebar model dispatch) ]
            Border.create [
                Grid.row 1
                Grid.column 1
                Border.margin (Thickness(20., 14., 20., 12.))
                Border.child (Grid.create [
                    Grid.rowDefinitions "Auto,*"
                    Grid.rowSpacing 8.
                    Grid.children [
                        Border.create [
                            Border.isVisible model.Status.IsSome
                            Border.child (match model.Status with
                                          | Some message -> (banner message model.StatusError dispatch :> IView)
                                          | None -> (Border.create [] :> IView))
                        ]
                        Border.create [ Grid.row 1; Border.child workspaceBody ]
                    ]
                ])
            ]
            Border.create [ Grid.row 2; Grid.columnSpan 2; Border.child (statusBar model dispatch) ]
            if model.Dragging then dropOverlay ()
        ]
    ]
