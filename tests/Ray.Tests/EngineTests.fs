module Ray.Tests.EngineTests

open System
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Xunit
open Ray.Core
open Ray.Engine

[<Fact>]
let ``remove while waiting for magnet metadata drops the task and does not resurrect`` () =
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory tmp |> ignore
    let destDir = Path.Combine(tmp, "dl")
    Directory.CreateDirectory destDir |> ignore

    use http = new HttpClient()
    use store = new TaskStore(Path.Combine(tmp, "ray.db"))
    use manager =
        new DownloadManager({ EngineSettings.defaults with SaveDirectory = destDir }, store, http)

    let started = new ManualResetEventSlim(false)
    let finished = new ManualResetEventSlim(false)

    manager.Register(
        Torrent,
        fun ctx ->
            task {
                try
                    ctx.Sink.SetFileName "正在获取磁力元数据…"
                    started.Set()
                    do! Task.Delay(Timeout.InfiniteTimeSpan).WaitAsync(ctx.Ct)
                finally
                    finished.Set()
            }
            :> Task
    )

    let events = ResizeArray<EngineEvent>()
    use _sub = manager.Events.Subscribe events.Add

    let info =
        manager.Add("magnet:?xt=urn:btih:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", destDir)

    Assert.True(started.Wait(TimeSpan.FromSeconds 5.0), "handler did not start")

    manager.Remove(info.Id, false)

    Assert.Empty(manager.Snapshot())
    Assert.Empty(store.LoadAll())
    Assert.Contains(events, fun e -> e = TaskRemoved info.Id)

    Assert.True(finished.Wait(TimeSpan.FromSeconds 5.0), "handler did not observe cancel")
    Assert.Empty(store.LoadAll())
    Assert.Empty(manager.Snapshot())
