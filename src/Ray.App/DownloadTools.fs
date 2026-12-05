namespace Ray.App

open System
open System.Threading
open System.Threading.Tasks
open Avalonia
open Avalonia.Controls
open Avalonia.Controls.Templates
open Avalonia.Layout
open Avalonia.Media
open Avalonia.Platform.Storage
open Ray.Core
open Ray.Engine
open Ray.Http

module private ToolLayout =
    let stack spacing (controls: Control list) =
        let panel = StackPanel(Spacing = spacing)
        for control in controls do panel.Children.Add control
        panel

    let row controls =
        let panel = stack 6. controls
        panel.Orientation <- Orientation.Horizontal
        panel

    let columns widths (children: Control list) =
        let grid = Grid(ColumnDefinitions = ColumnDefinitions.Parse widths, ColumnSpacing = 8.)
        for index, child in List.indexed children do
            Grid.SetColumn(child, index)
            grid.Children.Add child
        grid

    let text value = TextBlock(Text = value, FontSize = 12., Foreground = Theme.muted, VerticalAlignment = VerticalAlignment.Center)
    let heading value = TextBlock(Text = value, FontSize = 14., FontWeight = FontWeight.SemiBold)
    let clipped value =
        let label = TextBlock(Text = value, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center)
        ToolTip.SetTip(label, value)
        label

    let field label (target: Control) (editor: Control) =
        stack 2. [Label(Content = label, Target = target, Padding = Thickness 0., FontSize = 12., Foreground = Theme.muted); editor]

    let card (body: Control) =
        Border(Child = body, Padding = Thickness 14., Background = Theme.surface,
               BorderBrush = Theme.line, BorderThickness = Thickness 1., CornerRadius = CornerRadius 8.)

    let button label style hint =
        let control = Button(Content = label)
        control.Classes.Add style
        ToolTip.SetTip(control, hint)
        control

    let scrolling (body: Control) =
        ScrollViewer(Content = body, HorizontalScrollBarVisibility = Primitives.ScrollBarVisibility.Disabled)

open ToolLayout

type DownloadToolsView(manager: DownloadManager) as this =
    inherit UserControl()

    let http = RequestTransport.CreateClient()
    let mutable cancellation: CancellationTokenSource option = None
    let mutable zipCancellation: CancellationTokenSource option = None
    let mutable offlineIndex = None
    let textBox id hint value = TextBox(Name = id, PlaceholderText = hint, Text = value)
    let startUrl = textBox "CrawlUrl" "https://…" ""
    let depth = textBox "CrawlDepth" "0–20" "2"
    let limit = textBox "CrawlLimit" "最多发现的链接和资源数" "100"
    let filter = textBox "CrawlFilter" "例如 .pdf,.zip" ""
    let offline = textBox "OfflineDirectory" "留空仅预览链接" ""
    let sameSite = CheckBox(Content = "仅抓取同站链接", IsChecked = Nullable true)
    let scan = button "开始抓取" "primary" "从起始地址发现页面与文件"
    let cancel = button "取消抓取" "quiet" "停止当前抓取"
    let add = button "勾选结果加入队列" "secondary" "将勾选的链接加入所选队列"
    let openPage = button "打开离线页面" "secondary" "打开保存的本地页面"
    let status = text ""
    let results = StackPanel(Spacing = 2.)
    let mutable queues = manager.Queues()
    let queue = ComboBox(Name = "CrawlQueue", ItemsSource = (queues |> List.map _.Name), SelectedIndex = 0)
    let mutable disposed = false
    let refreshQueueChoices () =
        if not disposed then
            let current = manager.Queues()
            let choicesOf items = items |> List.map (fun (q: DownloadQueue) -> q.Id, q.Name)
            if choicesOf current <> choicesOf queues then
                let selected = queues |> List.tryItem queue.SelectedIndex |> Option.map _.Id
                queues <- current
                queue.ItemsSource <- (queues |> List.map _.Name)
                queue.SelectedIndex <- queues |> List.tryFindIndex (fun q -> Some q.Id = selected) |> Option.defaultValue 0
    let queueSubscription =
        manager.QueueChanged.Subscribe(fun () -> Avalonia.Threading.Dispatcher.UIThread.Post refreshQueueChoices)
    let choices = ResizeArray<CrawlItem * CheckBox>()
    let mutable selectedCount = 0
    let count = text ""
    let crawlEmptyText = "输入起始地址并点击“开始抓取”，这里会列出可加入队列的文件与页面。"
    let crawlEmpty = TextBlock(Name = "CrawlEmpty", Text = crawlEmptyText, Foreground = Theme.muted,
                               TextWrapping = TextWrapping.Wrap, Margin = Thickness(0., 8.))
    let selectionButtons = ResizeArray<Button>()
    let tabs = TabControl(Name = "DownloadToolTabs", Padding = Thickness(0., 10., 0., 0.))
    let zipInput = textBox "ZipSource" "HTTP(S) 地址或本地 ZIP 文件路径" ""
    let previewZip = button "预览 ZIP" "primary" "读取压缩包目录"
    let zipStatus = text ""
    let zipEntries = ListBox(Background = Theme.input, MinHeight = 80.)
    let scanner = manager.ScannerSettings
    let scanEnabled = CheckBox(Content = "下载完成后调用本地扫描器", IsChecked = Nullable scanner.Enabled)
    let scannerExe = textBox "ScannerExecutable" "本地可执行文件路径" scanner.Executable
    let scannerArgs = textBox "ScannerArguments" "每行一个参数" (String.Join("\n", scanner.Arguments))
    let threatCodes = textBox "ScannerThreatCodes" "1,2" (String.Join(",", scanner.ThreatExitCodes))
    let scanTimeout = textBox "ScannerTimeout" "1–3600" (string scanner.TimeoutSeconds)
    let saveScanner = button "保存扫描器设置" "primary" "应用到后续下载"
    let scannerStatus = text ""

    let selectionStatus () =
        count.Text <- $"已勾选 {selectedCount} / {choices.Count}"
        add.IsEnabled <- selectedCount > 0
        for control in selectionButtons do
            control.IsEnabled <- choices.Count > 0
            control.IsVisible <- choices.Count > 0

    let select label predicate =
        let action = button label "small" label
        action.IsEnabled <- choices.Count > 0
        action.IsVisible <- choices.Count > 0
        selectionButtons.Add action
        action.Click.Add(fun _ ->
            for item, checkbox in choices do
                if checkbox.IsEnabled then checkbox.IsChecked <- Nullable(predicate item (checkbox.IsChecked.GetValueOrDefault())))
        action

    let browse label (editor: TextBox) (pick: unit -> Task<string option>) (feedback: TextBlock) =
        let action = button label "secondary" label
        action.Click.Add(fun _ ->
            task {
                try
                    let! path = pick ()
                    path |> Option.iter (fun path -> editor.Text <- path)
                with ex -> feedback.Text <- ex.Message
            } |> ignore)
        columns "*,Auto" [editor; action]

    let pickFolder () = task {
        let top = TopLevel.GetTopLevel this
        let! chosen = top.StorageProvider.OpenFolderPickerAsync(FolderPickerOpenOptions(Title = "选择离线保存目录"))
        return chosen |> Seq.tryHead |> Option.bind (fun item -> Option.ofObj (item.TryGetLocalPath()))
    }

    let pickFile label pattern () = task {
        let kind = FilePickerFileType(label, Patterns = [|pattern|])
        let top = TopLevel.GetTopLevel this
        let! chosen = top.StorageProvider.OpenFilePickerAsync(FilePickerOpenOptions(Title = label, FileTypeFilter = [|kind; FilePickerFileTypes.All|]))
        return chosen |> Seq.tryHead |> Option.bind (fun item -> Option.ofObj (item.TryGetLocalPath()))
    }

    let zipTableRow path (size: TextBlock) =
        size.HorizontalAlignment <- HorizontalAlignment.Right
        columns "*,110" [path; size]

    do
        tabs.Classes.Add("tools-tabs")
        this.Background <- Theme.canvas
        cancel.IsEnabled <- false
        openPage.IsEnabled <- false
        for feedback in [status; zipStatus; scannerStatus] do feedback.TextWrapping <- TextWrapping.Wrap
        selectionStatus ()

        let alignedBottom (control: Control) =
            control.VerticalAlignment <- VerticalAlignment.Bottom
            control
        let crawlForm = card (stack 7. [
            columns "*,Auto" [field "起始地址" startUrl startUrl; alignedBottom (row [cancel; scan])]
            columns "*,*,2*,1.5*" [
                field "抓取深度" depth depth
                field "发现上限" limit limit
                field "扩展名过滤" filter filter
                field "目标队列" queue queue
            ]
            columns "*,Auto" [field "离线保存目录" offline (browse "浏览" offline pickFolder status)
                              alignedBottom sameSite]
        ])
        let resultHeader = columns "Auto,*,Auto" [
            heading "抓取结果"; count
            row [
                select "全选" (fun _ _ -> true)
                select "取消全选" (fun _ _ -> false)
                select "反选" (fun _ selected -> not selected)
                select "仅选文件" (fun item _ -> not item.IsPage)
            ]
        ]
        let resultCard = card (stack 8. [
            resultHeader
            crawlEmpty
            results
        ])
        let crawlScroll = scrolling (stack 10. [ crawlForm; resultCard ])
        crawlScroll.Name <- "CrawlContent"
        let resultFooter = columns "*,Auto" [status; row [openPage; add]]
        let showResultFooter () = resultFooter.IsVisible <- not (String.IsNullOrWhiteSpace status.Text)
        showResultFooter ()
        status.PropertyChanged.Add(fun change ->
            if change.Property = TextBlock.TextProperty then showResultFooter ())
        let crawlPanel = Grid(RowDefinitions = RowDefinitions.Parse("*,Auto"), RowSpacing = 10.)
        Grid.SetRow(resultFooter, 1)
        crawlPanel.Children.Add crawlScroll
        crawlPanel.Children.Add resultFooter

        let zipPanel = Grid(RowDefinitions = RowDefinitions.Parse("Auto,*"), RowSpacing = 10.)
        let zipForm = card (stack 8. [
            field "压缩包地址或路径" zipInput (columns "*,Auto" [browse "选择本地 ZIP" zipInput (pickFile "选择 ZIP 文件" "*.zip") zipStatus; previewZip])
            zipStatus
        ])
        zipEntries.ItemTemplate <- FuncDataTemplate<ZipEntryPreview>(fun entry _ ->
            // The virtualizing panel clears a row's content when it recycles the container.
            if isNull (box entry) then null
            else
                let size = text (Format.bytes entry.Size)
                size.FontFamily <- Theme.mono
                zipTableRow (clipped entry.Path) size :> Control)
        let zipTable = Grid(RowDefinitions = RowDefinitions.Parse("Auto,*"), RowSpacing = 6.)
        let tableHeader = zipTableRow (heading "文件路径") (text "文件大小")
        tableHeader.Margin <- Thickness(10., 0.)
        zipTable.Children.Add tableHeader
        Grid.SetRow(zipEntries, 1)
        zipTable.Children.Add zipEntries
        let zipCard = card zipTable
        Grid.SetRow(zipCard, 1)
        zipPanel.Children.Add zipForm
        zipPanel.Children.Add zipCard

        scannerArgs.AcceptsReturn <- true
        scannerArgs.Height <- 120.
        scannerArgs.VerticalContentAlignment <- VerticalAlignment.Top
        scannerArgs.FontFamily <- Theme.mono
        let scannerPanel = card (stack 10. [
            scanEnabled
            field "扫描器可执行文件" scannerExe (browse "浏览" scannerExe (pickFile "选择扫描器" "*.exe") scannerStatus)
            field "调用参数" scannerArgs scannerArgs
            text "每行一个参数。{file} 代表下载文件的完整路径，无需额外引号。"
            columns "*,*" [
                field "威胁退出码（逗号分隔，0 表示通过）" threatCodes threatCodes
                field "执行超时（1–3600 秒）" scanTimeout scanTimeout
            ]
            columns "*,Auto" [scannerStatus; saveScanner]
        ])
        tabs.ItemsSource <-
            [ TabItem(Header = "站点抓取", Content = crawlPanel)
              TabItem(Header = "ZIP 预览", Content = zipPanel)
              TabItem(Header = "下载后扫描", Content = scrolling scannerPanel) ]
        let header = StackPanel(Spacing = 4.)
        header.Children.Add(TextBlock(Text = "下载工具", FontSize = 23., FontWeight = FontWeight.SemiBold))
        header.Children.Add(TextBlock(Text = "站点抓取、ZIP 目录预览与下载后扫描。", FontSize = 12., Foreground = Theme.muted))
        let root = Grid(RowDefinitions = RowDefinitions.Parse("Auto,*"), RowSpacing = 6.)
        Grid.SetRow(tabs, 1)
        root.Children.Add header
        root.Children.Add tabs
        this.Content <- root
        scan.Click.Add(fun _ ->
            let run () = task {
                use cts = new CancellationTokenSource()
                cancellation <- Some cts
                scan.IsEnabled <- false
                cancel.IsEnabled <- true
                openPage.IsEnabled <- false
                choices.Clear()
                selectedCount <- 0
                selectionStatus ()
                results.Children.Clear()
                crawlEmpty.IsVisible <- false
                status.Text <- "正在发现链接…"
                try
                    let integer label (value: string) =
                        match Int32.TryParse value with true, number -> number | _ -> invalidArg label "深度和数量必须为整数"
                    let options =
                        { StartUrl = startUrl.Text
                          MaxDepth = integer "depth" depth.Text
                          MaxItems = integer "limit" limit.Text
                          SameSite = sameSite.IsChecked = Nullable true
                          Extensions = filter.Text
                          OfflineDirectory = if String.IsNullOrWhiteSpace offline.Text then None else Some offline.Text }
                    let! found = SiteCrawler.crawl http options cts.Token
                    for item in found.Items do
                        let selected = not item.IsPage && item.Error.IsNone
                        let checkbox = CheckBox(IsChecked = Nullable selected, IsEnabled = item.Error.IsNone)
                        let address = clipped item.Url
                        let kind = if item.IsPage then "页面" else "文件"
                        let details = stack 2. [
                            address
                            match item.Error with
                            | Some error -> TextBlock(Text = error, Foreground = Theme.red, TextWrapping = TextWrapping.Wrap)
                            | None -> ()
                        ]
                        checkbox.Content <- columns "42,*" [text kind; details]
                        checkbox.HorizontalContentAlignment <- HorizontalAlignment.Stretch
                        checkbox.HorizontalAlignment <- HorizontalAlignment.Stretch
                        ToolTip.SetTip(checkbox, item.Url)
                        choices.Add(item, checkbox)
                        if selected then selectedCount <- selectedCount + 1
                        checkbox.IsCheckedChanged.Add(fun _ ->
                            selectedCount <- selectedCount + (if checkbox.IsChecked.GetValueOrDefault() then 1 else -1)
                            selectionStatus ())
                        results.Children.Add checkbox
                    selectionStatus ()
                    offlineIndex <- found.OfflineIndex
                    openPage.IsEnabled <- offlineIndex.IsSome
                    status.Text <- $"发现 {found.Items.Length} 项" + (if found.LimitReached then "，已达到数量上限" else "")
                with
                | :? OperationCanceledException -> status.Text <- "已取消抓取"
                | ex -> status.Text <- ex.Message
                if choices.Count = 0 then
                    crawlEmpty.Text <- "没有发现符合条件的链接。请调整起始地址、抓取深度或扩展名过滤后重试。"
                    crawlEmpty.IsVisible <- true
                else
                    crawlEmpty.Text <- crawlEmptyText
                    crawlEmpty.IsVisible <- false
                selectionStatus ()
                cancellation <- None
                scan.IsEnabled <- true
                cancel.IsEnabled <- false
            }
            run () |> ignore)
        cancel.Click.Add(fun _ -> cancellation |> Option.iter _.Cancel())
        add.Click.Add(fun _ ->
            let mutable added = 0
            let errors = ResizeArray<string>()
            for item, selected in choices do
                if selected.IsChecked = Nullable true && item.Error.IsNone then
                    try
                        let selectedQueue = queues |> List.tryItem queue.SelectedIndex |> Option.map _.Id
                        manager.Add(item.Url, "", ?queueId = selectedQueue, addOnly = true) |> ignore
                        selected.IsChecked <- Nullable false
                        added <- added + 1
                    with ex -> errors.Add ex.Message
            status.Text <- $"已加入 {added} 个任务（仅添加）" + (if errors.Count > 0 then "；" + String.Join("；", errors) else ""))
        openPage.Click.Add(fun _ -> offlineIndex |> Option.iter Shell.openPath)
        saveScanner.Click.Add(fun _ ->
            try
                let settings =
                    { Enabled = scanEnabled.IsChecked.GetValueOrDefault()
                      Executable = scannerExe.Text.Trim()
                      Arguments = scannerArgs.Text.Split('\n', StringSplitOptions.RemoveEmptyEntries) |> Array.map (fun value -> value.TrimEnd '\r')
                      ThreatExitCodes = threatCodes.Text.Split(',', StringSplitOptions.RemoveEmptyEntries) |> Array.map (fun value -> Int32.Parse(value.Trim()))
                      TimeoutSeconds = Int32.Parse(scanTimeout.Text.Trim()) }
                manager.ConfigureScanner settings
                scannerStatus.Text <- "扫描器设置已保存"
            with ex -> scannerStatus.Text <- ex.Message)
        previewZip.Click.Add(fun _ ->
            let run () = task {
                use cts = new CancellationTokenSource()
                zipCancellation <- Some cts
                previewZip.IsEnabled <- false
                try
                    zipStatus.Text <- "正在读取 ZIP 目录…"
                    zipEntries.ItemsSource <- Array.empty<ZipEntryPreview>
                    let source = zipInput.Text.Trim()
                    let! result =
                        if (RequestContext.tryHttpUri source).IsSome then ZipPreview.remote http source RequestContext.empty cts.Token
                        else ZipPreview.local source cts.Token
                    match result with
                    | Error message -> zipStatus.Text <- message
                    | Ok entries ->
                        zipEntries.ItemsSource <- List.toArray entries
                        zipStatus.Text <- $"共 {entries.Length} 项（仅预览目录，不解压文件）"
                with
                | :? OperationCanceledException -> zipStatus.Text <- "ZIP 预览已取消"
                | ex -> zipStatus.Text <- ex.Message
                zipCancellation <- None
                previewZip.IsEnabled <- true
            }
            run () |> ignore)
    interface IDisposable with
        member _.Dispose() =
            disposed <- true
            queueSubscription.Dispose()
            cancellation |> Option.iter _.Cancel()
            zipCancellation |> Option.iter _.Cancel()
            http.Dispose()
