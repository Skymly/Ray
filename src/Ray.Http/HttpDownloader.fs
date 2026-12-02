namespace Ray.Http

open System
open System.Buffers
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Ray.Core
open Ray.Engine

module HttpDownload =
    exception private SourceChanged

    type private RangeLease =
        { mutable Chunk: Chunks.Chunk
          mutable Cursor: int64
          mutable WritingUntil: int64
          mutable Active: bool }

    let private bufferSize = 128 * 1024

    let fetchBytes (transport: RequestTransport) (allowSensitive: bool) (limiter: BandwidthLimiter) (uri: Uri) (ct: CancellationToken) = task {
        let! result = transport.Get(uri, None, ct, allowSensitive = allowSensitive)
        use resp = result.Response
        DownloadResponse.ensureSuccess resp
        use! stream = resp.Content.ReadAsStreamAsync ct
        use ms = new IO.MemoryStream()
        let buffer = ArrayPool<byte>.Shared.Rent bufferSize

        try
            let mutable looping = true

            while looping do
                let! n = stream.ReadAsync(Memory(buffer, 0, buffer.Length), ct)

                if n = 0 then
                    looping <- false
                else
                    do! limiter.WaitAsync(n, ct)
                    ms.Write(buffer, 0, n)

            return ms.ToArray()
        finally
            ArrayPool<byte>.Shared.Return buffer
    }

    let private copyToWriter
        (stream: IO.Stream)
        (writer: DiskWriter)
        (offset: int64)
        (maxBytes: int64 option)
        (limiter: BandwidthLimiter)
        (sink: ISessionSink)
        (ct: CancellationToken)
        =
        task {
            let buffer = ArrayPool<byte>.Shared.Rent bufferSize
            let mutable written = 0L

            try
                let mutable looping = true

                while looping do
                    let remaining =
                        match maxBytes with
                        | Some max -> int (min (int64 buffer.Length) (max - written))
                        | None -> buffer.Length

                    if remaining <= 0 then
                        looping <- false
                    else
                        let! n = stream.ReadAsync(Memory(buffer, 0, remaining), ct)

                        if n = 0 then
                            looping <- false
                        else
                            do! limiter.WaitAsync(n, ct)
                            do! writer.WriteAsync(offset + written, ReadOnlyMemory(buffer, 0, n), ct)
                            written <- written + int64 n
                            sink.AddBytes(int64 n)

                match maxBytes with
                | Some expected when written <> expected ->
                    raise (RequestFailure($"下载数据不足（收到 {written} 字节，应为 {expected} 字节）", true))
                | _ -> ()

                return written
            finally
                ArrayPool<byte>.Shared.Return buffer
        }

    let private downloadRange
        (transport: RequestTransport)
        (probe: ProbeResult)
        (lease: RangeLease)
        (sync: obj)
        (writer: DiskWriter)
        (limiter: BandwidthLimiter)
        (sink: ISessionSink)
        (ct: CancellationToken)
        =
        task {
            let first, last =
                lock sync (fun () -> lease.Cursor, lease.Chunk.Offset + lease.Chunk.Length - 1L)
            let range = Headers.RangeHeaderValue(first, last)
            let! result = transport.Get(probe.Uri, Some range, ct, allowSensitive = probe.CanSendSensitive, ?ifRange = probe.Validator)
            use resp = result.Response
            if resp.StatusCode = HttpStatusCode.OK || int resp.StatusCode = 416 then
                raise SourceChanged
            DownloadResponse.ensureSuccess resp

            let contentRange = resp.Content.Headers.ContentRange
            if resp.StatusCode <> HttpStatusCode.PartialContent || isNull contentRange
               || contentRange.Unit <> "bytes" || not contentRange.HasRange || not contentRange.HasLength
               || contentRange.From.Value <> first || contentRange.To.Value <> last
               || (resp.Content.Headers.ContentLength.HasValue && resp.Content.Headers.ContentLength.Value <> last - first + 1L) then
                raise (RequestFailure("服务器返回的 Content-Range 与请求区间不符", false))
            if Some contentRange.Length.Value <> probe.Total || HttpProbe.validator resp <> probe.Validator then
                raise SourceChanged
            if resp.Content.Headers.ContentEncoding.Count > 0 then
                raise (RequestFailure("分段响应编码不一致", false))

            use! stream = resp.Content.ReadAsStreamAsync ct
            let buffer = ArrayPool<byte>.Shared.Rent bufferSize
            try
                let mutable reading = true
                while reading do
                    let remaining = lock sync (fun () -> lease.Chunk.Offset + lease.Chunk.Length - lease.Cursor)
                    if remaining = 0L then reading <- false
                    else
                        let! received = stream.ReadAsync(Memory(buffer, 0, int (min remaining (int64 buffer.Length))), ct)
                        if received = 0 then
                            raise (RequestFailure("分段数据不足", true))
                        // Reserve the actual write while holding the same lock as splitting.
                        // A split can never reclaim an in-flight disk write.
                        let offset, count =
                            lock sync (fun () ->
                                let count = min (int64 received) (lease.Chunk.Offset + lease.Chunk.Length - lease.Cursor) |> int
                                lease.WritingUntil <- lease.Cursor + int64 count
                                lease.Cursor, count)
                        if received > count then limiter.AccountBytes(int64 (received - count))
                        if count > 0 then
                            do! limiter.WaitAsync(count, ct)
                            do! writer.WriteAsync(offset, ReadOnlyMemory(buffer, 0, count), ct)
                            lock sync (fun () -> lease.Cursor <- offset + int64 count)
                            sink.AddBytes(int64 count)
            finally
                ArrayPool<byte>.Shared.Return buffer
        }

    let private downloadSingle
        (transport: RequestTransport)
        (probe: ProbeResult)
        (writer: DiskWriter)
        (limiter: BandwidthLimiter)
        (sink: ISessionSink)
        (ct: CancellationToken)
        =
        task {
            let! result = transport.Get(probe.Uri, None, ct, allowSensitive = probe.CanSendSensitive)
            use resp = result.Response
            DownloadResponse.ensureSuccess resp
            if resp.StatusCode <> HttpStatusCode.OK || resp.Content.Headers.ContentEncoding.Count > 0 then
                raise (RequestFailure("完整下载响应无效", false))
            writer.SetLength 0L
            sink.SetDownloaded 0L

            use! stream = resp.Content.ReadAsStreamAsync ct
            let expected =
                if resp.Content.Headers.ContentLength.HasValue then Some resp.Content.Headers.ContentLength.Value
                else None
            let! written = copyToWriter stream writer 0L expected limiter sink ct
            writer.SetLength written
            writer.Flush()
            sink.SetTotal written
            return ()
        }

    let private attempt (ctx: SessionContext) (fullDownload: bool) =
        task {
            use transport = RequestTransport.Create(ctx.Http, ctx.Info.Url, ctx.RequestContext)
            let! probe =
                HttpProbe.retry ctx.Settings.MaxRetries (HttpProbe.probeWith transport) ctx.Ct

            let dest = ctx.ResolveDestination probe.FileName

            ctx.Sink.SetFileName (IO.Path.GetFileName dest)
            ctx.Sink.SetSavePath dest

            match probe.Total with
            | Some n -> ctx.Sink.SetTotal n
            | None -> ()

            match probe.Total, probe.AcceptRanges && probe.Validator.IsSome && not fullDownload with
            | Some total, true ->
                let existing = ctx.Store.LoadChunks ctx.Info.Id
                let source = Some(probe.Validator.Value, total)
                let validLayout =
                    let mutable next = 0L
                    let valid =
                        existing |> List.sortBy (fun c -> c.Offset) |> List.forall (fun c ->
                            let valid = c.Offset = next && c.Length > 0L && c.Length <= total - next
                            next <- next + c.Length
                            valid)
                    valid && next = total
                let canResume =
                    ctx.Store.LoadHttpSource ctx.Info.Id = source
                    && IO.File.Exists dest && IO.FileInfo(dest).Length = total
                    && validLayout

                let chunks =
                    if not canResume then
                        // Invalidate persisted completion before changing bytes or identity.
                        ctx.Store.SaveChunks(ctx.Info.Id, [])
                        use reset = new DiskWriter(dest, None)
                        reset.SetLength 0L
                        reset.SetLength total
                        reset.Flush()
                        ctx.Store.SaveHttpSource(ctx.Info.Id, source)
                        let created = Chunks.split total ctx.Settings.ChunkSizeBytes
                        ctx.Store.SaveChunks(ctx.Info.Id, created)
                        created
                    else
                        existing

                let pending = chunks |> List.filter (fun c -> not c.Completed)

                let already =
                    chunks
                    |> List.choose (fun c -> if c.Completed then Some c.Length else None)
                    |> List.fold (+) 0L

                ctx.Sink.SetDownloaded already

                if pending.IsEmpty then
                    return ()
                else
                    use writer = new DiskWriter(dest, Some total)
                    use workersCts = CancellationTokenSource.CreateLinkedTokenSource ctx.Ct
                    let ct = workersCts.Token
                    let sync = obj ()
                    let leases =
                        ResizeArray(chunks |> List.map (fun chunk ->
                            { Chunk = chunk; Cursor = chunk.Offset; WritingUntil = chunk.Offset; Active = false }))
                    ctx.ObserveChunks(fun () ->
                        lock sync (fun () ->
                            leases |> Seq.sortBy (fun lease -> lease.Chunk.Offset)
                            |> Seq.map (fun lease ->
                                { Chunks.Snapshot.Offset = lease.Chunk.Offset
                                  Chunks.Size = lease.Chunk.Length
                                  Chunks.WrittenBytes = if lease.Chunk.Completed then lease.Chunk.Length else lease.Cursor - lease.Chunk.Offset
                                  Chunks.Activity =
                                    if lease.Chunk.Completed then Chunks.Written
                                    elif lease.Active then Chunks.Transferring
                                    else Chunks.Pending }) |> Seq.toArray))
                    let mutable nextIndex = (chunks |> List.map (fun c -> c.Index) |> List.max) + 1
                    let acquire () =
                        lock sync (fun () ->
                            match leases |> Seq.tryFind (fun lease -> not lease.Active && not lease.Chunk.Completed) with
                            | Some lease ->
                                lease.Active <- true
                                Some lease
                            | None ->
                                let donor =
                                    leases
                                    |> Seq.filter (fun lease ->
                                        lease.Active && not lease.Chunk.Completed && lease.Cursor > lease.Chunk.Offset
                                        && lease.Chunk.Offset + lease.Chunk.Length - max lease.Cursor lease.WritingUntil >= 32_768L)
                                    |> Seq.sortByDescending (fun lease ->
                                        lease.Chunk.Offset + lease.Chunk.Length - max lease.Cursor lease.WritingUntil)
                                    |> Seq.tryHead
                                match donor with
                                | None -> None
                                | Some donor ->
                                    let finish = donor.Chunk.Offset + donor.Chunk.Length
                                    let safeStart = max donor.Cursor donor.WritingUntil
                                    let boundary = safeStart + (finish - safeStart) / 2L
                                    let tail =
                                        { Chunk = { Index = nextIndex; Offset = boundary; Length = finish - boundary; Completed = false }
                                          Cursor = boundary; WritingUntil = boundary; Active = true }
                                    nextIndex <- nextIndex + 1
                                    donor.Chunk <- { donor.Chunk with Length = boundary - donor.Chunk.Offset }
                                    leases.Add tail
                                    ctx.Store.SaveChunks(ctx.Info.Id, leases |> Seq.map (fun lease -> lease.Chunk) |> Seq.toList)
                                    Some tail)
                    let mutable inflight = 0

                    let worker () = task {
                        let mutable looping = true

                        while looping do
                            ct.ThrowIfCancellationRequested()
                            match acquire () with
                            | None ->
                                if lock sync (fun () -> leases |> Seq.forall (fun lease -> lease.Chunk.Completed)) then
                                    looping <- false
                                else do! Task.Delay(20, ct)
                            | Some lease ->
                                    Interlocked.Increment &inflight |> ignore
                                    ctx.Sink.SetConnections inflight

                                    try
                                        do! ctx.Gate.WaitAsync ct

                                        try
                                            let mutable retries = ctx.Settings.MaxRetries
                                            let mutable finished = false
                                            while not finished do
                                                try
                                                    do! downloadRange transport probe lease sync writer ctx.Limiter ctx.Sink ct
                                                    finished <- true
                                                with
                                                | SourceChanged -> return raise SourceChanged
                                                | ex when retries > 0 && HttpProbe.isTransient ex && not ct.IsCancellationRequested ->
                                                    retries <- retries - 1
                                                    do! Task.Delay(300, ct)
                                            writer.Flush()
                                            lock sync (fun () ->
                                                lease.Chunk <- { lease.Chunk with Completed = true }
                                                lease.Active <- false
                                                ctx.Store.SetChunkCompleted(ctx.Info.Id, lease.Chunk.Index))
                                        finally
                                            ctx.Gate.Release() |> ignore
                                    finally
                                        Interlocked.Decrement &inflight |> ignore
                                        ctx.Sink.SetConnections(max 0 inflight)
                    }

                    let failureLock = obj ()
                    let mutable failure = None
                    let guardedWorker () = task {
                        try do! worker ()
                        with ex ->
                            lock failureLock (fun () ->
                                if failure.IsNone then failure <- Some ex)
                            workersCts.Cancel()
                    }
                    let workers = Array.init ctx.Settings.ConnectionsPerTask (fun _ -> guardedWorker () :> Task)
                    do! Task.WhenAll workers
                    if ctx.Ct.IsCancellationRequested then
                        writer.Flush()
                        let checkpoints =
                            leases
                            |> Seq.sortBy (fun lease -> lease.Chunk.Offset)
                            |> Seq.collect (fun lease ->
                                let written = lease.Cursor - lease.Chunk.Offset
                                if lease.Chunk.Completed || written = 0L then [ lease.Chunk ]
                                else
                                    [ { lease.Chunk with Length = written; Completed = true }
                                      if written < lease.Chunk.Length then
                                          { lease.Chunk with Offset = lease.Cursor; Length = lease.Chunk.Length - written; Completed = false } ])
                            |> Seq.mapi (fun index chunk -> { chunk with Index = index })
                            |> Seq.toList
                        ctx.Store.SaveChunks(ctx.Info.Id, checkpoints)
                    failure |> Option.iter raise

                    if leases |> Seq.exists (fun lease -> not lease.Chunk.Completed) then
                        raise (RequestFailure("分块未全部完成", true))
            | _ ->
                use writer = new DiskWriter(dest, probe.Total)
                ctx.Store.SaveChunks(ctx.Info.Id, [])
                ctx.Store.SaveHttpSource(ctx.Info.Id, None)
                ctx.Sink.SetConnections 1
                do! ctx.Gate.WaitAsync ctx.Ct

                try
                    do!
                        HttpProbe.retry
                            ctx.Settings.MaxRetries
                            (fun ct ->
                                downloadSingle
                                    transport
                                    probe
                                    writer
                                    ctx.Limiter
                                    ctx.Sink
                                    ct)
                            ctx.Ct
                finally
                    ctx.Gate.Release() |> ignore
                    ctx.Sink.SetConnections 0
        }

    let start (ctx: SessionContext) : Task =
        task {
            let mutable finished = false
            let mutable changes = 0
            let mutable retries = ctx.Settings.MaxRetries
            while not finished do
                try
                    do! attempt ctx (changes >= 2)
                    finished <- true
                with
                | SourceChanged when changes < 3 && not ctx.Ct.IsCancellationRequested ->
                    ctx.Store.SaveChunks(ctx.Info.Id, [])
                    ctx.Store.SaveHttpSource(ctx.Info.Id, None)
                    changes <- changes + 1
                | ex when retries > 0 && HttpProbe.isTransient ex && not ctx.Ct.IsCancellationRequested ->
                    retries <- retries - 1
                    do! Task.Delay(300, ctx.Ct)
        } :> Task
