namespace Ray.Core

open System

type TaskId = TaskId of Guid

module TaskId =
    let create () = TaskId(Guid.NewGuid())
    let toString (TaskId g) = g.ToString("N")
    let parse (s: string) = TaskId(Guid.Parse s)

type Protocol =
    | Http
    | Ftp
    | Hls
    | Torrent

module Protocol =
    let toString =
        function
        | Http -> "http"
        | Ftp -> "ftp"
        | Hls -> "hls"
        | Torrent -> "torrent"

    let parse (s: string) =
        match s.ToLowerInvariant() with
        | "http" -> Http
        | "ftp" -> Ftp
        | "hls" -> Hls
        | "torrent" -> Torrent
        | other -> failwith $"unknown protocol: {other}"

type TaskState =
    | Queued
    | Running
    | Paused
    | Completed
    | Failed
    | Canceled

module TaskState =
    let toString =
        function
        | Queued -> "queued"
        | Running -> "running"
        | Paused -> "paused"
        | Completed -> "completed"
        | Failed -> "failed"
        | Canceled -> "canceled"

    let parse (s: string) =
        match s.ToLowerInvariant() with
        | "queued" -> Queued
        | "running" -> Running
        | "paused" -> Paused
        | "completed" -> Completed
        | "failed" -> Failed
        | "canceled" -> Canceled
        | other -> failwith $"unknown state: {other}"

type Progress =
    { Downloaded: int64
      Total: int64 option
      BytesPerSecond: int64
      Connections: int }

module Progress =
    let empty =
        { Downloaded = 0L
          Total = None
          BytesPerSecond = 0L
          Connections = 0 }

    let percent p =
        match p.Total with
        | Some total when total > 0L -> float p.Downloaded / float total * 100.0
        | _ -> 0.0

type TaskInfo =
    { Id: TaskId
      Url: string
      FileName: string
      SavePath: string
      Protocol: Protocol
      State: TaskState
      Progress: Progress
      Error: string option
      CreatedAt: DateTimeOffset }

type EngineEvent =
    | TaskAdded of TaskInfo
    | TaskUpdated of TaskInfo
    | TaskRemoved of TaskId

type EngineSettings =
    { SaveDirectory: string
      ConnectionsPerTask: int
      GlobalConnections: int
      ChunkSizeBytes: int
      MaxRetries: int
      MaxConcurrentTasks: int
      SpeedLimitBytesPerSecond: int64 option }

module EngineSettings =
    let defaultSaveDirectory () =
        let home = Environment.GetFolderPath Environment.SpecialFolder.UserProfile
        IO.Path.Combine(home, "Downloads", "Ray")

    let defaults =
        { SaveDirectory = defaultSaveDirectory ()
          ConnectionsPerTask = 8
          GlobalConnections = 32
          ChunkSizeBytes = 4 * 1024 * 1024
          MaxRetries = 5
          MaxConcurrentTasks = 3
          SpeedLimitBytesPerSecond = None }

    let appDataDirectory () =
        match Environment.GetEnvironmentVariable "RAY_DATA_DIRECTORY" with
        | path when not (String.IsNullOrWhiteSpace path) -> IO.Path.GetFullPath path
        | _ ->
            let root = Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData
            IO.Path.Combine(root, "Ray")

    let clamp (settings: EngineSettings) =
        { settings with
            ConnectionsPerTask = settings.ConnectionsPerTask |> max 1 |> min 64
            GlobalConnections = settings.GlobalConnections |> max 1 |> min 256
            ChunkSizeBytes = settings.ChunkSizeBytes |> max 64_000 |> min (64 * 1024 * 1024)
            MaxRetries = settings.MaxRetries |> max 0 |> min 20
            MaxConcurrentTasks = settings.MaxConcurrentTasks |> max 1 |> min 20
            SpeedLimitBytesPerSecond =
                match settings.SpeedLimitBytesPerSecond with
                | Some n when n > 0L -> Some n
                | _ -> None }
