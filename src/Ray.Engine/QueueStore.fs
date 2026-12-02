namespace Ray.Engine

open System
open System.Globalization
open Microsoft.Data.Sqlite
open Ray.Core

type QueuePlan =
    { StartAt: DateTimeOffset
      StopAt: DateTimeOffset option
      RepeatEvery: TimeSpan option
      RedownloadCompleted: bool }

type CompletionAction =
    | NoAction
    | PlaySound
    | OpenFolder
    | RunCommand of executable: string * arguments: string list
    | ExitRay

module CompletionAction =
    let encode action =
        let parts =
            match action with
            | NoAction -> ["none"]
            | PlaySound -> ["sound"]
            | OpenFolder -> ["folder"]
            | ExitRay -> ["exit"]
            | RunCommand(exe, args) -> "command" :: exe :: args
        System.Text.Json.JsonSerializer.Serialize(List.toArray parts)

    let decode json =
        match System.Text.Json.JsonSerializer.Deserialize<string array>(json: string) |> Array.toList with
        | ["sound"] -> PlaySound
        | ["folder"] -> OpenFolder
        | ["exit"] -> ExitRay
        | "command" :: exe :: args -> RunCommand(exe, args)
        | _ -> NoAction

type DownloadQueue =
    { Id: Guid
      Name: string
      IsRunning: bool
      Plan: QueuePlan option
      Completion: CompletionAction }

module DownloadQueue =
    let DefaultId = Guid.Empty

type internal QueueDefinition =
    { Queue: DownloadQueue
      EvaluatedThrough: DateTimeOffset option }

type internal QueueMembership =
    { QueueId: Guid
      Position: int64
      Held: bool
      ManualRun: bool
      RepeatFileName: string option }

module internal QueueSchedule =
    let validate (plan: QueuePlan) =
        match plan.RepeatEvery with
        | None when plan.RedownloadCompleted ->
            invalidArg "plan" "重新下载已完成任务需要设置周期间隔"
        | Some interval when interval < TimeSpan.FromMinutes 1.0 ->
            invalidArg "plan" "重复间隔至少为 1 分钟"
        | _ -> ()

        match plan.StopAt with
        | Some stop when stop <= plan.StartAt ->
            invalidArg "plan" "停止时间必须晚于启动时间"
        | Some stop when plan.RepeatEvery |> Option.exists (fun interval -> stop - plan.StartAt >= interval) ->
            invalidArg "plan" "启停时间之差必须小于重复间隔"
        | _ -> ()

    let due (now: DateTimeOffset) (after: DateTimeOffset) (anchor: DateTimeOffset) repeat =
        if now < anchor then
            None
        else
            let occurrence =
                match repeat with
                | Some (interval: TimeSpan) ->
                    let periods = (now - anchor).Ticks / interval.Ticks
                    anchor.ToUniversalTime().AddTicks(periods * interval.Ticks)
                | None -> anchor

            if occurrence > after then Some occurrence else None

type internal QueueStore(dbPath: string) =
    let connection = new SqliteConnection(SqliteConnectionStringBuilder(DataSource = dbPath).ToString())

    let parameter (command: SqliteCommand) name (value: obj) =
        command.Parameters.AddWithValue(name, value) |> ignore

    let dateValue (date: DateTimeOffset option) =
        date |> Option.map (fun value -> box (value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)))
        |> Option.defaultValue (box DBNull.Value)

    let readDate (reader: SqliteDataReader) column =
        if reader.IsDBNull column then None
        else Some(DateTimeOffset.Parse(reader.GetString column, CultureInfo.InvariantCulture))

    let addColumn tableName columnName declaration =
        let exists =
            use query = connection.CreateCommand()
            query.CommandText <- $"PRAGMA table_info({tableName});"
            use reader = query.ExecuteReader()
            let mutable found = false
            while not found && reader.Read() do
                found <- reader.GetString(1) = columnName
            found

        if not exists then
            use alter = connection.CreateCommand()
            alter.CommandText <- $"ALTER TABLE {tableName} ADD COLUMN {columnName} {declaration};"
            alter.ExecuteNonQuery() |> ignore

    do
        connection.Open()
        use schema = connection.CreateCommand()
        schema.CommandText <-
            """
            PRAGMA foreign_keys=ON;
            PRAGMA synchronous=FULL;
            CREATE TABLE IF NOT EXISTS download_queues (
                id TEXT PRIMARY KEY,
                name TEXT NOT NULL,
                running INTEGER NOT NULL,
                start_at TEXT,
                stop_at TEXT,
                repeat_ticks INTEGER,
                evaluated_through TEXT,
                redownload_completed INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS queue_membership (
                task_id TEXT PRIMARY KEY REFERENCES tasks(id) ON DELETE CASCADE,
                queue_id TEXT NOT NULL REFERENCES download_queues(id),
                position INTEGER NOT NULL,
                held INTEGER NOT NULL,
                manual_run INTEGER NOT NULL DEFAULT 0,
                repeat_file_name TEXT
            );
            INSERT OR IGNORE INTO download_queues (id, name, running) VALUES ($default, '默认队列', 1);
            """
        parameter schema "$default" (DownloadQueue.DefaultId.ToString("N"))
        schema.ExecuteNonQuery() |> ignore
        addColumn "download_queues" "completion" "TEXT"
        addColumn "download_queues" "redownload_completed" "INTEGER NOT NULL DEFAULT 0"
        addColumn "queue_membership" "repeat_file_name" "TEXT"

    let writeDefinition (transaction: SqliteTransaction) (definition: QueueDefinition) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <-
            """
            INSERT INTO download_queues (id, name, running, start_at, stop_at, repeat_ticks, evaluated_through, redownload_completed, completion)
            VALUES ($id, $name, $running, $start, $stop, $repeat, $through, $redownload, $completion)
            ON CONFLICT(id) DO UPDATE SET name=excluded.name, running=excluded.running, start_at=excluded.start_at,
                stop_at=excluded.stop_at, repeat_ticks=excluded.repeat_ticks, evaluated_through=excluded.evaluated_through,
                redownload_completed=excluded.redownload_completed, completion=excluded.completion;
            """
        parameter command "$id" (definition.Queue.Id.ToString("N"))
        parameter command "$completion" (CompletionAction.encode definition.Queue.Completion)
        parameter command "$name" definition.Queue.Name
        parameter command "$running" (if definition.Queue.IsRunning then 1 else 0)
        parameter command "$start" (definition.Queue.Plan |> Option.map _.StartAt |> dateValue)
        parameter command "$stop" (definition.Queue.Plan |> Option.bind _.StopAt |> dateValue)
        let repeat = definition.Queue.Plan |> Option.bind _.RepeatEvery |> Option.map (fun value -> box value.Ticks)
        parameter command "$repeat" (Option.defaultValue (box DBNull.Value) repeat)
        parameter command "$through" (dateValue definition.EvaluatedThrough)
        let redownload = definition.Queue.Plan |> Option.exists _.RedownloadCompleted
        parameter command "$redownload" (if redownload then 1 else 0)
        command.ExecuteNonQuery() |> ignore

    let writeMember (transaction: SqliteTransaction) (id: TaskId, membership: QueueMembership) =
        use command = connection.CreateCommand()
        command.Transaction <- transaction
        command.CommandText <-
            """
            INSERT INTO queue_membership (task_id, queue_id, position, held, manual_run, repeat_file_name)
            VALUES ($task, $queue, $position, $held, $manual, $repeatFileName)
            ON CONFLICT(task_id) DO UPDATE SET queue_id=excluded.queue_id, position=excluded.position,
                held=excluded.held, manual_run=excluded.manual_run, repeat_file_name=excluded.repeat_file_name;
            """
        parameter command "$task" (TaskId.toString id)
        parameter command "$queue" (membership.QueueId.ToString("N"))
        parameter command "$position" membership.Position
        parameter command "$held" (if membership.Held then 1 else 0)
        parameter command "$manual" (if membership.ManualRun then 1 else 0)
        parameter command "$repeatFileName" (membership.RepeatFileName |> Option.map box |> Option.defaultValue (box DBNull.Value))
        command.ExecuteNonQuery() |> ignore

    let resetForRedownload (transaction: SqliteTransaction) (info: TaskInfo) =
        let id = TaskId.toString info.Id
        use resetTask = connection.CreateCommand()
        resetTask.Transaction <- transaction
        resetTask.CommandText <-
            """
            UPDATE tasks SET file_name=$file, save_path=$path, state='queued', downloaded=0, total=NULL, error=NULL
            WHERE id=$id AND state='completed';
            """
        parameter resetTask "$id" id
        parameter resetTask "$file" info.FileName
        parameter resetTask "$path" info.SavePath
        if resetTask.ExecuteNonQuery() <> 1 then
            invalidOp "已完成任务已变更，无法重新下载"

        use deleteChunks = connection.CreateCommand()
        deleteChunks.Transaction <- transaction
        deleteChunks.CommandText <- "DELETE FROM chunks WHERE task_id=$id; DELETE FROM hls_checkpoint WHERE task_id=$id;"
        parameter deleteChunks "$id" id
        deleteChunks.ExecuteNonQuery() |> ignore

    member _.LoadQueues() =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT id, name, running, start_at, stop_at, repeat_ticks, evaluated_through, redownload_completed, completion FROM download_queues"
        use reader = command.ExecuteReader()

        [ while reader.Read() do
              let plan =
                  readDate reader 3
                  |> Option.map (fun start ->
                      { StartAt = start
                        StopAt = readDate reader 4
                        RepeatEvery = if reader.IsDBNull 5 then None else Some(TimeSpan.FromTicks(reader.GetInt64 5))
                        RedownloadCompleted = reader.GetInt64 7 <> 0L })

              yield
                  { Queue =
                      { Id = Guid.Parse(reader.GetString 0)
                        Name = reader.GetString 1
                        IsRunning = reader.GetInt64 2 <> 0L
                        Plan = plan
                        Completion = if reader.IsDBNull 8 then NoAction else CompletionAction.decode (reader.GetString 8) }
                    EvaluatedThrough = readDate reader 6 } ]

    member _.LoadMembership() =
        use command = connection.CreateCommand()
        command.CommandText <- "SELECT task_id, queue_id, position, held, manual_run, repeat_file_name FROM queue_membership"
        use reader = command.ExecuteReader()

        [ while reader.Read() do
              yield
                  TaskId.parse (reader.GetString 0),
                  { QueueId = Guid.Parse(reader.GetString 1)
                    Position = reader.GetInt64 2
                    Held = reader.GetInt64 3 <> 0L
                    ManualRun = reader.GetInt64 4 <> 0L
                    RepeatFileName = if reader.IsDBNull 5 then None else Some(reader.GetString 5) } ]
        |> Map.ofList

    member _.Save(definition: QueueDefinition option, memberships: (TaskId * QueueMembership) list, ?resetTasks: TaskInfo list, ?deleteQueue: Guid) =
        use transaction = connection.BeginTransaction()
        definition |> Option.iter (writeDefinition transaction)
        for membership in memberships do
            writeMember transaction membership
        for info in defaultArg resetTasks [] do
            resetForRedownload transaction info
        for id in Option.toList deleteQueue do
            use delete = connection.CreateCommand()
            delete.Transaction <- transaction
            delete.CommandText <- "DELETE FROM download_queues WHERE id=$id"
            parameter delete "$id" (id.ToString("N"))
            delete.ExecuteNonQuery() |> ignore
        transaction.Commit()

    interface IDisposable with
        member _.Dispose() = connection.Dispose()
