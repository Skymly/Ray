namespace Ray.Engine

open System
open System.IO
open System.Text.Json
open Ray.Core

module SettingsStore =
    [<CLIMutable>]
    type Payload =
        { SaveDirectory: string
          ConnectionsPerTask: int
          GlobalConnections: int
          MaxConcurrentTasks: int
          SpeedLimitBytesPerSecond: Nullable<int64> }

    let private options =
        JsonSerializerOptions(WriteIndented = true, PropertyNameCaseInsensitive = true)

    let path () =
        Path.Combine(EngineSettings.appDataDirectory (), "settings.json")

    let loadFrom (file: string) (defaults: EngineSettings) =
        try
            if not (File.Exists file) then
                defaults
            else
                let payload = JsonSerializer.Deserialize<Payload>(File.ReadAllText file, options)

                if isNull (box payload) then
                    defaults
                else
                    let speed =
                        if payload.SpeedLimitBytesPerSecond.HasValue && payload.SpeedLimitBytesPerSecond.Value > 0L then
                            Some payload.SpeedLimitBytesPerSecond.Value
                        else
                            None

                    { defaults with
                        SaveDirectory =
                            if String.IsNullOrWhiteSpace payload.SaveDirectory then
                                defaults.SaveDirectory
                            else
                                payload.SaveDirectory
                        ConnectionsPerTask =
                            if payload.ConnectionsPerTask > 0 then
                                payload.ConnectionsPerTask
                            else
                                defaults.ConnectionsPerTask
                        GlobalConnections =
                            if payload.GlobalConnections > 0 then
                                payload.GlobalConnections
                            else
                                defaults.GlobalConnections
                        MaxConcurrentTasks =
                            if payload.MaxConcurrentTasks > 0 then
                                payload.MaxConcurrentTasks
                            else
                                defaults.MaxConcurrentTasks
                        SpeedLimitBytesPerSecond = speed }
                    |> EngineSettings.clamp
        with _ ->
            defaults

    let saveTo (file: string) (settings: EngineSettings) =
        let clamped = EngineSettings.clamp settings
        let dir = Path.GetDirectoryName file

        if not (String.IsNullOrEmpty dir) then
            Directory.CreateDirectory dir |> ignore

        let payload =
            { SaveDirectory = clamped.SaveDirectory
              ConnectionsPerTask = clamped.ConnectionsPerTask
              GlobalConnections = clamped.GlobalConnections
              MaxConcurrentTasks = clamped.MaxConcurrentTasks
              SpeedLimitBytesPerSecond =
                match clamped.SpeedLimitBytesPerSecond with
                | Some n -> Nullable n
                | None -> Nullable() }

        File.WriteAllText(file, JsonSerializer.Serialize(payload, options))

    let load () =
        let defaults =
            { EngineSettings.defaults with
                SaveDirectory = EngineSettings.defaultSaveDirectory () }

        loadFrom (path ()) defaults

    let save (settings: EngineSettings) =
        try
            saveTo (path ()) settings
        with _ ->
            ()
