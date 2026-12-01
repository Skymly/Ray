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
        Application.Current.Styles.Add(FluentTheme())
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
            let selector = controls<ComboBox> window |> Seq.exactlyOne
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

            clock.Advance(TimeSpan.FromMinutes 1.)
            let current () = Assert.Single(manager.QueueTasks queue.Id)
            Assert.True(SpinWait.SpinUntil((fun () -> (current ()).SavePath <> original.SavePath && (current ()).State = Completed), 6000))
            Assert.Equal("queue fixture", File.ReadAllText original.SavePath)
            Assert.Equal("queue fixture", File.ReadAllText((current ()).SavePath))
            clock.Advance(TimeSpan.FromMinutes 1.)
            Assert.True(SpinWait.SpinUntil((fun () -> not (getQueue ()).IsRunning), 6000))
        finally
            window.Close()
    finally
        SqliteConnection.ClearAllPools()
        Directory.Delete(directory, true)
