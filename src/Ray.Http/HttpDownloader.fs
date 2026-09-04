namespace Ray.Http

open System
open System.Buffers
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open Ray.Core
open Ray.Engine

module HttpDownload =
    let private bufferSize = 128 * 1024

    let fetchBytes (http: HttpClient) (limiter: BandwidthLimiter) (sink: ISessionSink) (uri: Uri) (ct: CancellationToken) = task {
        use req = new HttpRequestMessage(HttpMethod.Get, uri)
        use! resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
        resp.EnsureSuccessStatusCode() |> ignore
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
                    sink.AddBytes(int64 n)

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

            try
                let mutable written = 0L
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
                    failwith $"短读: {written}/{expected} @ {offset}"
                | _ -> ()

                return written
            finally
                ArrayPool<byte>.Shared.Return buffer
        }

    let private downloadRange
        (http: HttpClient)
        (uri: Uri)
        (chunk: Chunks.Chunk)
        (writer: DiskWriter)
        (limiter: BandwidthLimiter)
        (sink: ISessionSink)
        (ct: CancellationToken)
        =
        task {
            use req = new HttpRequestMessage(HttpMethod.Get, uri)
            let last = chunk.Offset + chunk.Length - 1L
            req.Headers.Range <- Headers.RangeHeaderValue(chunk.Offset, last)
            use! resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)

            if resp.StatusCode <> HttpStatusCode.PartialContent then
                if resp.StatusCode = HttpStatusCode.OK && chunk.Offset = 0L then
                    ()
                else
                    failwith $"Range 未被接受: HTTP {int resp.StatusCode}"

            resp.EnsureSuccessStatusCode() |> ignore
            use! stream = resp.Content.ReadAsStreamAsync ct
            let! _ = copyToWriter stream writer chunk.Offset (Some chunk.Length) limiter sink ct
            return ()
        }

    let private downloadSingle
        (http: HttpClient)
        (uri: Uri)
        (resumeFrom: int64)
        (writer: DiskWriter)
        (limiter: BandwidthLimiter)
        (sink: ISessionSink)
        (ct: CancellationToken)
        =
        task {
            use req = new HttpRequestMessage(HttpMethod.Get, uri)

            if resumeFrom > 0L then
                req.Headers.Range <- Headers.RangeHeaderValue(resumeFrom, Nullable())

            use! resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)

            let offset =
                if resumeFrom > 0L && resp.StatusCode <> HttpStatusCode.PartialContent then
                    0L
                else
                    resumeFrom

            resp.EnsureSuccessStatusCode() |> ignore
            use! stream = resp.Content.ReadAsStreamAsync ct
            let! _ = copyToWriter stream writer offset None limiter sink ct
            return ()
        }

    let start (ctx: SessionContext) : Task =
        task {
            let! probe =
                HttpProbe.retry ctx.Settings.MaxRetries (fun ct -> HttpProbe.probe ctx.Http ctx.Info.Url ct) ctx.Ct

            let destDir = IO.Path.GetDirectoryName ctx.Info.SavePath

            let dest =
                let candidate = IO.Path.Combine(destDir, probe.FileName)
                let existingChunks = ctx.Store.LoadChunks ctx.Info.Id

                if IO.File.Exists ctx.Info.SavePath || not existingChunks.IsEmpty then
                    ctx.Info.SavePath
                else
                    FileNames.uniquePath candidate

            ctx.Sink.SetFileName (IO.Path.GetFileName dest)
            ctx.Sink.SetSavePath dest

            match probe.Total with
            | Some n -> ctx.Sink.SetTotal n
            | None -> ()

            match probe.Total, probe.AcceptRanges with
            | Some 0L, _ -> return ()
            | Some total, true ->
                let existing = ctx.Store.LoadChunks ctx.Info.Id

                let chunks =
                    if existing.IsEmpty then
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

                if already > 0L then
                    ctx.Sink.SetDownloaded already

                if pending.IsEmpty then
                    return ()
                else
                    use writer = new DiskWriter(dest, Some total)
                    let queue = Channel.CreateUnbounded<Chunks.Chunk>()

                    for c in pending do
                        do! queue.Writer.WriteAsync(c, ctx.Ct)

                    queue.Writer.Complete()

                    let workerCount =
                        min ctx.Settings.ConnectionsPerTask pending.Length |> max 1

                    ctx.Sink.SetConnections workerCount
                    let mutable remaining = pending.Length
                    let mutable inflight = 0

                    let worker () = task {
                        let mutable looping = true

                        while looping do
                            let! has = queue.Reader.WaitToReadAsync ctx.Ct

                            if not has then
                                looping <- false
                            else
                                match queue.Reader.TryRead() with
                                | false, _ -> ()
                                | true, chunk ->
                                    Interlocked.Increment &inflight |> ignore
                                    ctx.Sink.SetConnections inflight

                                    try
                                        do! ctx.Gate.WaitAsync ctx.Ct

                                        try
                                            do!
                                                HttpProbe.retry
                                                    ctx.Settings.MaxRetries
                                                    (fun ct ->
                                                        downloadRange ctx.Http probe.Uri chunk writer ctx.Limiter ctx.Sink ct)
                                                    ctx.Ct

                                            ctx.Store.SetChunkCompleted(ctx.Info.Id, chunk.Index)
                                            Interlocked.Decrement &remaining |> ignore
                                        finally
                                            ctx.Gate.Release() |> ignore
                                    finally
                                        Interlocked.Decrement &inflight |> ignore
                                        ctx.Sink.SetConnections(max 0 inflight)
                    }

                    let workers = Array.init workerCount (fun _ -> worker () :> Task)
                    do! Task.WhenAll workers

                    if remaining <> 0 then
                        failwith "分块未全部完成"
            | _ ->
                use writer = new DiskWriter(dest, probe.Total)
                ctx.Sink.SetConnections 1
                do! ctx.Gate.WaitAsync ctx.Ct

                try
                    do!
                        HttpProbe.retry
                            ctx.Settings.MaxRetries
                            (fun ct ->
                                downloadSingle
                                    ctx.Http
                                    probe.Uri
                                    ctx.Info.Progress.Downloaded
                                    writer
                                    ctx.Limiter
                                    ctx.Sink
                                    ct)
                            ctx.Ct
                finally
                    ctx.Gate.Release() |> ignore
                    ctx.Sink.SetConnections 0
        }
        :> Task
