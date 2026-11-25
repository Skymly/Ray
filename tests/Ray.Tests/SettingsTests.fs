module Ray.Tests.SettingsTests

open System
open System.IO
open Xunit
open Ray.Core
open Ray.Engine

[<Fact>]
let ``settings roundtrip keeps user choices`` () =
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory tmp |> ignore
    let file = Path.Combine(tmp, "settings.json")

    let original =
        { EngineSettings.defaults with
            SaveDirectory = Path.Combine(tmp, "downloads")
            ConnectionsPerTask = 12
            MaxConcurrentTasks = 4
            SpeedLimitBytesPerSecond = Some(256L * 1024L) }

    SettingsStore.saveTo file original
    let loaded = SettingsStore.loadFrom file EngineSettings.defaults

    Assert.Equal(original.SaveDirectory, loaded.SaveDirectory)
    Assert.Equal(12, loaded.ConnectionsPerTask)
    Assert.Equal(4, loaded.MaxConcurrentTasks)
    Assert.Equal(Some(256L * 1024L), loaded.SpeedLimitBytesPerSecond)

[<Fact>]
let ``settings clamp drops non-positive limits`` () =
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory tmp |> ignore
    let file = Path.Combine(tmp, "settings.json")

    SettingsStore.saveTo
        file
        { EngineSettings.defaults with
            MaxConcurrentTasks = 0
            ConnectionsPerTask = 0
            SpeedLimitBytesPerSecond = Some 0L }

    let loaded = SettingsStore.loadFrom file EngineSettings.defaults
    Assert.True(loaded.MaxConcurrentTasks >= 1)
    Assert.True(loaded.ConnectionsPerTask >= 1)
    Assert.True(loaded.SpeedLimitBytesPerSecond.IsNone)
