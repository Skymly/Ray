namespace Ray.Engine

open System
open Microsoft.Data.Sqlite
open Ray.Core

type TaskStore(dbPath: string) =
    let directory = IO.Path.GetDirectoryName dbPath

    do
        if not (String.IsNullOrEmpty directory) then
            IO.Directory.CreateDirectory directory |> ignore

    let conn =
        let c = new SqliteConnection($"Data Source={dbPath}")
        c.Open()
        c

    let exec (sql: string) =
        use cmd = conn.CreateCommand()
        cmd.CommandText <- sql
        cmd.ExecuteNonQuery() |> ignore

    do
        exec "PRAGMA journal_mode=WAL;"
        exec "PRAGMA synchronous=NORMAL;"
        exec
            """
            CREATE TABLE IF NOT EXISTS tasks (
                id TEXT PRIMARY KEY,
                url TEXT NOT NULL,
                file_name TEXT NOT NULL,
                save_path TEXT NOT NULL,
                protocol TEXT NOT NULL,
                state TEXT NOT NULL,
                downloaded INTEGER NOT NULL,
                total INTEGER,
                error TEXT,
                created_at TEXT NOT NULL
            );
            """
        exec
            """
            CREATE TABLE IF NOT EXISTS chunks (
                task_id TEXT NOT NULL,
                idx INTEGER NOT NULL,
                offset INTEGER NOT NULL,
                length INTEGER NOT NULL,
                completed INTEGER NOT NULL,
                PRIMARY KEY (task_id, idx)
            );
            """

    let add (cmd: SqliteCommand) name (value: obj) =
        cmd.Parameters.AddWithValue(name, if isNull value then box DBNull.Value else value)
        |> ignore

    member _.Upsert(info: TaskInfo) =
        use cmd = conn.CreateCommand()
        cmd.CommandText <-
            """
            INSERT INTO tasks (id, url, file_name, save_path, protocol, state, downloaded, total, error, created_at)
            VALUES ($id, $url, $file, $path, $proto, $state, $down, $total, $err, $created)
            ON CONFLICT(id) DO UPDATE SET
                url=excluded.url,
                file_name=excluded.file_name,
                save_path=excluded.save_path,
                protocol=excluded.protocol,
                state=excluded.state,
                downloaded=excluded.downloaded,
                total=excluded.total,
                error=excluded.error;
            """
        add cmd "$id" (TaskId.toString info.Id)
        add cmd "$url" info.Url
        add cmd "$file" info.FileName
        add cmd "$path" info.SavePath
        add cmd "$proto" (Protocol.toString info.Protocol)
        add cmd "$state" (TaskState.toString info.State)
        add cmd "$down" info.Progress.Downloaded
        add cmd "$total" (info.Progress.Total |> Option.map box |> Option.defaultValue (box DBNull.Value))
        add cmd "$err" (info.Error |> Option.map box |> Option.defaultValue (box DBNull.Value))
        add cmd "$created" (info.CreatedAt.ToString "o")
        cmd.ExecuteNonQuery() |> ignore

    member _.LoadAll() =
        use cmd = conn.CreateCommand()
        cmd.CommandText <-
            "SELECT id, url, file_name, save_path, protocol, state, downloaded, total, error, created_at FROM tasks ORDER BY created_at"
        use reader = cmd.ExecuteReader()

        [ while reader.Read() do
              let total =
                  if reader.IsDBNull 7 then None else Some(reader.GetInt64 7)

              let error =
                  if reader.IsDBNull 8 then None else Some(reader.GetString 8)

              yield
                  { Id = TaskId.parse (reader.GetString 0)
                    Url = reader.GetString 1
                    FileName = reader.GetString 2
                    SavePath = reader.GetString 3
                    Protocol = Protocol.parse (reader.GetString 4)
                    State = TaskState.parse (reader.GetString 5)
                    Progress =
                      { Downloaded = reader.GetInt64 6
                        Total = total
                        BytesPerSecond = 0L
                        Connections = 0 }
                    Error = error
                    CreatedAt = DateTimeOffset.Parse(reader.GetString 9) } ]

    member _.Delete(id: TaskId) =
        let key = TaskId.toString id
        use chunks = conn.CreateCommand()
        chunks.CommandText <- "DELETE FROM chunks WHERE task_id=$id"
        add chunks "$id" key
        chunks.ExecuteNonQuery() |> ignore
        use tasks = conn.CreateCommand()
        tasks.CommandText <- "DELETE FROM tasks WHERE id=$id"
        add tasks "$id" key
        tasks.ExecuteNonQuery() |> ignore

    member _.SaveChunks(id: TaskId, chunks: Chunks.Chunk list) =
        let key = TaskId.toString id
        use del = conn.CreateCommand()
        del.CommandText <- "DELETE FROM chunks WHERE task_id=$id"
        add del "$id" key
        del.ExecuteNonQuery() |> ignore

        for c in chunks do
            use cmd = conn.CreateCommand()
            cmd.CommandText <-
                "INSERT INTO chunks (task_id, idx, offset, length, completed) VALUES ($id, $idx, $off, $len, $done)"
            add cmd "$id" key
            add cmd "$idx" c.Index
            add cmd "$off" c.Offset
            add cmd "$len" c.Length
            add cmd "$done" (if c.Completed then 1 else 0)
            cmd.ExecuteNonQuery() |> ignore

    member _.LoadChunks(id: TaskId) =
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "SELECT idx, offset, length, completed FROM chunks WHERE task_id=$id ORDER BY idx"
        add cmd "$id" (TaskId.toString id)
        use reader = cmd.ExecuteReader()

        [ while reader.Read() do
              yield
                  { Chunks.Index = reader.GetInt32 0
                    Chunks.Offset = reader.GetInt64 1
                    Chunks.Length = reader.GetInt64 2
                    Chunks.Completed = reader.GetInt32 3 = 1 } ]

    member _.SetChunkCompleted(id: TaskId, idx: int) =
        use cmd = conn.CreateCommand()
        cmd.CommandText <- "UPDATE chunks SET completed=1 WHERE task_id=$id AND idx=$idx"
        add cmd "$id" (TaskId.toString id)
        add cmd "$idx" idx
        cmd.ExecuteNonQuery() |> ignore

    member _.Dispose() = conn.Dispose()

    interface IDisposable with
        member this.Dispose() = this.Dispose()
