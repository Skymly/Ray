namespace Ray.Engine

open System
open System.Text
open System.Text.Json
open Microsoft.Data.Sqlite
open Ray.Core

type TaskStore(dbPath: string) =
    let directory = IO.Path.GetDirectoryName dbPath
    let sync = obj ()

    do
        if not (String.IsNullOrEmpty directory) then
            IO.Directory.CreateDirectory directory |> ignore

    let conn =
        let c = new SqliteConnection(SqliteConnectionStringBuilder(DataSource = dbPath, Pooling = false).ToString())
        c.Open()
        c

    let exec (sql: string) =
        use cmd = conn.CreateCommand()
        cmd.CommandText <- sql
        cmd.ExecuteNonQuery() |> ignore

    do
        exec "PRAGMA journal_mode=WAL;"
        exec "PRAGMA synchronous=NORMAL;"
        exec "PRAGMA foreign_keys=ON;"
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
        exec
            """
            CREATE TABLE IF NOT EXISTS request_options (
                task_id TEXT PRIMARY KEY REFERENCES tasks(id) ON DELETE CASCADE,
                protected_context BLOB,
                protected_source BLOB,
                file_name_override TEXT
            );
            """

    let add (cmd: SqliteCommand) name (value: obj) =
        cmd.Parameters.AddWithValue(name, if isNull value then box DBNull.Value else value)
        |> ignore

    let upsert (transaction: SqliteTransaction) (info: TaskInfo) =
        use cmd = conn.CreateCommand()
        cmd.Transaction <- transaction
        cmd.CommandText <-
            """
            INSERT INTO tasks (id, url, file_name, save_path, protocol, state, downloaded, total, error, created_at)
            VALUES ($id, $url, $file, $path, $proto, $state, $down, $total, $err, $created)
            ON CONFLICT(id) DO UPDATE SET
                url=CASE WHEN EXISTS (
                    SELECT 1 FROM request_options WHERE task_id=tasks.id AND protected_source IS NOT NULL
                ) THEN tasks.url ELSE excluded.url END,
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

    let secretPurpose id field = $"tasks/{TaskId.toString id}/{field}"

    let readProtectedSource (reader: SqliteDataReader) index id =
        if reader.IsDBNull index then None
        else
            reader.GetFieldValue<byte array> index
            |> UserSecrets.unprotect (secretPurpose id "source")
            |> Encoding.UTF8.GetString
            |> Some

    member internal _.DatabasePath = dbPath

    member _.Upsert(info: TaskInfo) =
        lock sync (fun () -> upsert null info)

    member _.Upsert(info: TaskInfo, context: RequestContext, queueId: Guid, position: int64, held: bool, ?fileNameOverride: string) =
        let protectedContext =
            if context = RequestContext.empty then null
            else
                JsonSerializer.SerializeToUtf8Bytes context
                |> UserSecrets.protect (secretPurpose info.Id "context")

        let storedSource, protectedSource =
            match Uri.TryCreate(info.Url, UriKind.Absolute) with
            | true, uri when OperatingSystem.IsWindows() && (uri.Scheme = "http" || uri.Scheme = "https")
                             && (uri.Query <> "" || uri.Fragment <> "") ->
                let sealedUrl = Encoding.UTF8.GetBytes info.Url |> UserSecrets.protect (secretPurpose info.Id "source")
                uri.GetLeftPart UriPartial.Path, sealedUrl
            | _ -> info.Url, null

        lock sync (fun () ->
            // The native host can acknowledge the task immediately after this commit.
            exec "PRAGMA synchronous=FULL;"
            try
                use transaction = conn.BeginTransaction()
                upsert transaction { info with Url = storedSource }

                if not (isNull protectedContext && isNull protectedSource && fileNameOverride.IsNone) then
                    use cmd = conn.CreateCommand()
                    cmd.Transaction <- transaction
                    cmd.CommandText <-
                        """
                        INSERT INTO request_options (task_id, protected_context, protected_source, file_name_override)
                        VALUES ($id, $context, $source, $file)
                        """
                    add cmd "$id" (TaskId.toString info.Id)
                    add cmd "$context" protectedContext
                    add cmd "$source" protectedSource
                    add cmd "$file" (Option.toObj fileNameOverride)
                    cmd.ExecuteNonQuery() |> ignore

                use membership = conn.CreateCommand()
                membership.Transaction <- transaction
                membership.CommandText <-
                    """
                    INSERT INTO queue_membership (task_id, queue_id, position, held)
                    VALUES ($id, $queue, $position, $held)
                    """
                add membership "$id" (TaskId.toString info.Id)
                add membership "$queue" (queueId.ToString "N")
                add membership "$position" position
                add membership "$held" (if held then 1 else 0)
                membership.ExecuteNonQuery() |> ignore
                transaction.Commit()
            finally
                exec "PRAGMA synchronous=NORMAL;")

    member _.LoadRequestOptions(id: TaskId) =
        lock sync (fun () ->
            use cmd = conn.CreateCommand()
            cmd.CommandText <- "SELECT protected_context, protected_source, file_name_override FROM request_options WHERE task_id=$id"
            add cmd "$id" (TaskId.toString id)
            use reader = cmd.ExecuteReader()

            if not (reader.Read()) then
                RequestContext.empty, None
            else
                try
                    readProtectedSource reader 1 id |> ignore
                    let context =
                        if reader.IsDBNull 0 then RequestContext.empty
                        else
                            let data = reader.GetFieldValue<byte array> 0 |> UserSecrets.unprotect (secretPurpose id "context")
                            JsonSerializer.Deserialize<RequestContext>(ReadOnlySpan<byte>(data))

                    let fileName = if reader.IsDBNull 2 then None else Some(reader.GetString 2)
                    context, fileName
                with _ ->
                    raise (InvalidOperationException("无法解密此任务的请求信息，请在当前 Windows 用户下重新添加。")))

    member _.LoadAll() =
        lock sync (fun () ->
            use cmd = conn.CreateCommand()
            cmd.CommandText <-
                """
                SELECT tasks.id, url, file_name, save_path, protocol, state, downloaded, total, error, created_at, protected_source
                FROM tasks LEFT JOIN request_options ON request_options.task_id = tasks.id
                ORDER BY created_at
                """
            use reader = cmd.ExecuteReader()

            [ while reader.Read() do
                  let total =
                      if reader.IsDBNull 7 then None else Some(reader.GetInt64 7)

                  let error =
                      if reader.IsDBNull 8 then None else Some(reader.GetString 8)

                  let id = TaskId.parse (reader.GetString 0)
                  let source =
                      try readProtectedSource reader 10 id |> Option.defaultValue (reader.GetString 1)
                      with _ -> ""

                  yield
                      { Id = id
                        Url = source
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
                        CreatedAt = DateTimeOffset.Parse(reader.GetString 9) } ])

    member _.Delete(id: TaskId) =
        lock sync (fun () ->
            let key = TaskId.toString id
            use chunks = conn.CreateCommand()
            chunks.CommandText <- "DELETE FROM chunks WHERE task_id=$id"
            add chunks "$id" key
            chunks.ExecuteNonQuery() |> ignore
            use tasks = conn.CreateCommand()
            tasks.CommandText <- "DELETE FROM tasks WHERE id=$id"
            add tasks "$id" key
            tasks.ExecuteNonQuery() |> ignore)

    member _.SaveChunks(id: TaskId, chunks: Chunks.Chunk list) =
        lock sync (fun () ->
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
                cmd.ExecuteNonQuery() |> ignore)

    member _.LoadChunks(id: TaskId) =
        lock sync (fun () ->
            use cmd = conn.CreateCommand()
            cmd.CommandText <- "SELECT idx, offset, length, completed FROM chunks WHERE task_id=$id ORDER BY idx"
            add cmd "$id" (TaskId.toString id)
            use reader = cmd.ExecuteReader()

            [ while reader.Read() do
                  yield
                      { Chunks.Index = reader.GetInt32 0
                        Chunks.Offset = reader.GetInt64 1
                        Chunks.Length = reader.GetInt64 2
                        Chunks.Completed = reader.GetInt32 3 = 1 } ])

    member _.SetChunkCompleted(id: TaskId, idx: int) =
        lock sync (fun () ->
            use cmd = conn.CreateCommand()
            cmd.CommandText <- "UPDATE chunks SET completed=1 WHERE task_id=$id AND idx=$idx"
            add cmd "$id" (TaskId.toString id)
            add cmd "$idx" idx
            cmd.ExecuteNonQuery() |> ignore)

    member _.Dispose() = lock sync conn.Dispose

    interface IDisposable with
        member this.Dispose() = this.Dispose()
