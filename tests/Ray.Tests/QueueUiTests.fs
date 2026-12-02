module Ray.Tests.QueueUiTests

open System
open System.IO
open System.Threading
open Avalonia
open Avalonia.Controls
open Avalonia.Headless
open Avalonia.Interactivity
open Avalonia.Themes.Fluent
open Avalonia.Threading
open Avalonia.VisualTree
open Microsoft.Data.Sqlite
open Xunit
open Ray.App
open Ray.Core
open Ray.Engine
open Ray.Http

type private TestClock(now: DateTimeOffset) =
    inherit TimeProvider()
    let mutable current = now.UtcTicks
    override _.GetUtcNow() = DateTimeOffset(Interlocked.Read(&current), TimeSpan.Zero)
    member _.Advance(interval: TimeSpan) = Interlocked.Add(&current, interval.Ticks) |> ignore

let private controls<'Control when 'Control :> Visual> (window: Window) =
    window.GetVisualDescendants()
    |> Seq.choose (function :? 'Control as control -> Some control | _ -> None)

[<Fact>]
let ``clipboard links deduplicate notifications and suppress Ray copies`` () =
    let history = ClipboardHistory()
    let links = "https://example.test/a.zip\r\nftp://example.test/b.bin\r\nhttps://example.test/a.zip"
    Assert.Equal(Some "https://example.test/a.zip\nftp://example.test/b.bin", history.Observe links)
    Assert.Equal(None, history.Observe links)
    history.Suppress "https://example.test/copied.zip"
    Assert.Equal(None, history.Observe "https://example.test/copied.zip")
    Assert.Equal(None, history.Observe "ordinary clipboard text")
    Assert.Equal(Some "https://example.test/new.zip", history.Observe "https://example.test/new.zip")

[<Fact>]
let ``queue controls save all plan fields and trigger recurring downloads`` () =
    let directory = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory directory |> ignore
    try
        let localTime = DateTime(2025, 2, 10, 10, 0, 0)
        let now = DateTimeOffset(localTime, TimeZoneInfo.Local.GetUtcOffset localTime)
        let clock = TestClock now
        use http = RequestTransport.CreateClient()
        use store = new TaskStore(Path.Combine(directory, "ray.db"))
        use manager = new DownloadManager({ EngineSettings.defaults with SaveDirectory = directory }, store, http, clock)
        manager.Register(Http, fun session ->
            task { File.WriteAllText(session.Info.SavePath, "queue fixture") })
        manager.LoadPersisted()
        let queue = manager.CreateQueue "表单验收队列"
        let original = manager.Add("https://example.test/sample.bin", directory, queueId = queue.Id, addOnly = true)
        manager.Resume original.Id
        Assert.True(SpinWait.SpinUntil((fun () -> (Assert.Single(manager.QueueTasks queue.Id)).State = Completed), 5000))

        AppBuilder.Configure<Application>().UseHeadless(AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting() |> ignore
        Theme.install Application.Current
        let window = MainWindow(manager, ignore)
        window.Show()

        let dispatch () = Dispatcher.UIThread.RunJobs()
        let click label =
            let button = controls<Button> window |> Seq.find (fun button -> Object.Equals(button.Content, label))
            button.RaiseEvent(RoutedEventArgs(Button.ClickEvent))
            dispatch ()
        let edit placeholder text =
            let input = controls<TextBox> window |> Seq.find (fun input -> input.PlaceholderText = placeholder)
            input.Text <- text
            dispatch ()
        let getQueue () = manager.Queues() |> List.find (fun current -> current.Id = queue.Id)

        try
            dispatch ()
            click "设置"
            click "下载工具"
            let tool = window.OwnedWindows |> Seq.exactlyOne
            let selector = controls<ComboBox> window |> Seq.find (fun control -> control.Name = "ThemeMode")
            selector.SelectedIndex <- 1
            dispatch ()
            Assert.Equal(Some "light", manager.ReadPreference "theme")
            Assert.Equal(Styling.ThemeVariant.Light, tool.ActualThemeVariant)
            Assert.Equal(Media.Color.Parse("#EFF3F8"), (tool.Background :?> Media.ISolidColorBrush).Color)
            window.Width <- 840.
            window.Height <- 520.
            window.SetRenderScaling(1.5)
            tool.Width <- 840.
            tool.Height <- 520.
            tool.SetRenderScaling(1.5)
            dispatch ()
            for name in ["QueueSelector"; "TaskFacet"; "TaskSort"; "DownloadUrl"] do
                let control = controls<Control> window |> Seq.find (fun c -> c.Name = name)
                let origin = control.TranslatePoint(Point(), window).Value
                Assert.InRange(origin.X, 0., window.ClientSize.Width - control.Bounds.Width + 1.)
            Assert.Equal(1.5, tool.RenderScaling)
            selector.SelectedIndex <- 2
            dispatch ()
            Assert.Equal(Styling.ThemeVariant.Default, Application.Current.RequestedThemeVariant)
            selector.SelectedIndex <- 0
            dispatch ()
            Assert.Equal(Styling.ThemeVariant.Dark, window.ActualThemeVariant)
            tool.Close()
            click "设置"
            store.SaveChunks(original.Id, [ { Index = 0; Offset = 0L; Length = 13L; Completed = true } ])
            click "详情"
            Assert.Single(controls<Grid> window |> Seq.filter (fun grid -> grid.Name = "ChunkMap")) |> ignore
            click "计算 SHA-256"
            let digest = Convert.ToHexString(Security.Cryptography.SHA256.HashData(File.ReadAllBytes original.SavePath))
            let shows text = controls<TextBlock> window |> Seq.exists (fun label -> label.Text = text)
            Assert.True(SpinWait.SpinUntil((fun () -> dispatch (); shows digest), 5000))
            edit "预期 SHA-256（可选）" "0000"
            Assert.True(shows "SHA-256 不匹配")
            edit "预期 SHA-256（可选）" (digest.ToLowerInvariant())
            Assert.True(shows "SHA-256 校验通过")
            click "收起"
            Assert.Empty(controls<Grid> window |> Seq.filter (fun grid -> grid.Name = "ChunkMap"))
            let selector = controls<ComboBox> window |> Seq.find (fun control -> control.Name = "QueueSelector")
            selector.SelectedIndex <- 2
            dispatch ()
            click "队列管理"
            edit "开始 yyyy-MM-dd HH:mm" "2025-02-10 10:01"
            edit "停止（可选）" "2025-02-10 10:02"
            edit "周期间隔（分钟）" "4"
            let repeat = controls<CheckBox> window |> Seq.exactlyOne
            repeat.IsChecked <- Nullable true
            dispatch ()
            click "保存计划"

            let plan = (getQueue ()).Plan |> Option.get
            Assert.Equal(now.AddMinutes 1., plan.StartAt)
            Assert.Equal(Some(now.AddMinutes 2.), plan.StopAt)
            Assert.Equal(Some(TimeSpan.FromMinutes 4.), plan.RepeatEvery)
            Assert.True plan.RedownloadCompleted
            Assert.False((getQueue ()).IsRunning)

            manager.SetCompletionAction(queue.Id, ExitRay)
            clock.Advance(TimeSpan.FromMinutes 1.)
            let current () = Assert.Single(manager.QueueTasks queue.Id)
            Assert.True(SpinWait.SpinUntil((fun () -> (current ()).SavePath <> original.SavePath && (current ()).State = Completed), 6000))
            Assert.True(SpinWait.SpinUntil((fun () -> dispatch (); window.OwnedWindows.Count > 0), 3000))
            let prompt = window.OwnedWindows |> Seq.exactlyOne
            let cancel = controls<Button> prompt |> Seq.find (fun b -> Object.Equals(b.Content, "取消退出"))
            cancel.RaiseEvent(RoutedEventArgs(Button.ClickEvent))
            dispatch ()
            Assert.Empty(window.OwnedWindows)
            Assert.Equal("queue fixture", File.ReadAllText original.SavePath)
            Assert.Equal("queue fixture", File.ReadAllText((current ()).SavePath))
            clock.Advance(TimeSpan.FromMinutes 1.)
            Assert.True(SpinWait.SpinUntil((fun () -> not (getQueue ()).IsRunning), 6000))

            click "分类规则"
            let documents = Path.Combine(directory, "documents")
            let once = Path.Combine(directory, "only-once")
            edit "分类规则" $"文档|.pdf|{documents}"
            click "保存分类规则"
            edit "粘贴 HTTP / m3u8 / magnet 链接，或拖入种子文件" "https://example.test/one.pdf\nhttps://example.test/two.pdf"
            click "仅添加"
            let names = controls<TextBox> window |> Seq.filter (fun input -> input.PlaceholderText = "文件名") |> Seq.toArray
            Assert.Equal(2, names.Length)
            names[0].Text <- "first.pdf"
            dispatch ()
            let directories = controls<TextBox> window |> Seq.filter (fun input -> input.PlaceholderText = "本次目录") |> Seq.toArray
            directories[1].Text <- once
            dispatch ()
            click "确认批量添加"
            let first = manager.Snapshot() |> List.find (fun task -> task.FileName = "first.pdf")
            let second = manager.Snapshot() |> List.find (fun task -> task.Url.EndsWith "two.pdf")
            Assert.Equal(documents, Path.GetDirectoryName first.SavePath)
            Assert.Equal(once, Path.GetDirectoryName second.SavePath)
            Assert.Equal(queue.Id, manager.QueueOf first.Id)
            Assert.Equal(directory, manager.Settings.SaveDirectory)
            let combo name = controls<ComboBox> window |> Seq.find (fun c -> c.Name = name)
            (combo "TaskSort").SelectedIndex <- 2
            dispatch ()
            let pdfNames () =
                controls<TextBlock> window |> Seq.map _.Text |> Seq.filter (fun name -> name = "first.pdf" || name = "two.pdf") |> Seq.toList
            Assert.True((pdfNames () = ["first.pdf"; "two.pdf"]), "sorted task cards")
            (combo "TaskFacet").SelectedIndex <- 2
            dispatch ()
            Assert.Empty(pdfNames ())
            (combo "TaskFacet").SelectedIndex <- 1
            dispatch ()
            edit "搜索文件名、链接或分类" "first"
            Assert.True((pdfNames () = ["first.pdf"]), "combined search and protocol")
            click "已完成"
            Assert.Empty(pdfNames ())
            click "全部"
            edit "搜索文件名、链接或分类" ""
            edit "留空：使用分类目录或全局默认目录" once
            click "设为默认"
            Assert.Equal(once, manager.Settings.SaveDirectory)
        finally
            window.Close()
    finally
        SqliteConnection.ClearAllPools()
        Directory.Delete(directory, true)

[<Fact>]
let ``second desktop signals the owner and independent data directories acquire their own lock`` () =
    let root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"))
    use primary = new DesktopInstance(root)
    Assert.True primary.IsPrimary
    use woken = new ManualResetEventSlim(false)
    use subscription = DesktopInstance.Listen(root, woken.Set)
    let mutable isolated = false
    let check = Thread(ThreadStart(fun () ->
        use other = new DesktopInstance(Path.Combine(root, "other"))
        use second = new DesktopInstance(root + Path.DirectorySeparatorChar.ToString())
        isolated <- other.IsPrimary && not second.IsPrimary))
    check.Start()
    Assert.True(check.Join(3000))
    Assert.True isolated
    Assert.True(woken.Wait(3000))
