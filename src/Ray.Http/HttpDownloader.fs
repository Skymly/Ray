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

    let fetchBytes (transport: RequestTransport) (allowSensitive: bool) (limiter: BandwidthLimiter) (sink: ISessionSink) (uri: Uri) (ct: CancellationToken) = task {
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
                    raise (RequestFailure($"下载数据不足（收到 {written} 字节，应为 {expected} 字节）", true))
                | _ -> ()

                return written
            finally
                ArrayPool<byte>.Shared.Return buffer
        }

    let private downloadRange
        (transport: RequestTransport)
        (probe: ProbeResult)
        (chunk: Chunks.Chunk)
        (writer: DiskWriter)
        (limiter: BandwidthLimiter)
        (sink: ISessionSink)
        (ct: CancellationToken)
        =
        task {
            let last = chunk.Offset + chunk.Length - 1L
            let range = Headers.RangeHeaderValue(chunk.Offset, last)
            let! result = transport.Get(probe.Uri, Some range, ct, allowSensitive = probe.CanSendSensitive)
            use resp = result.Response
            DownloadResponse.ensureSuccess resp

            if resp.StatusCode <> HttpStatusCode.PartialContent then
                if resp.StatusCode = HttpStatusCode.OK && chunk.Offset = 0L then
                    ()
                else
                    raise (RequestFailure($"服务器未接受分段请求（HTTP {int resp.StatusCode}）", false))

            use! stream = resp.Content.ReadAsStreamAsync ct
            let! _ = copyToWriter stream writer chunk.Offset (Some chunk.Length) limiter sink ct
            return ()
        }

    let private downloadSingle
        (transport: RequestTransport)
        (probe: ProbeResult)
        (resumeFrom: int64)
        (writer: DiskWriter)
        (limiter: BandwidthLimiter)
        (sink: ISessionSink)
        (ct: CancellationToken)
        =
        task {
            let range =
                if resumeFrom > 0L then Some(Headers.RangeHeaderValue(resumeFrom, Nullable())) else None

            let! result = transport.Get(probe.Uri, range, ct, allowSensitive = probe.CanSendSensitive)
            use resp = result.Response
            DownloadResponse.ensureSuccess resp

            let offset =
                if resumeFrom > 0L && resp.StatusCode <> HttpStatusCode.PartialContent then
                    0L
                else
                    resumeFrom

            use! stream = resp.Content.ReadAsStreamAsync ct
            let! _ = copyToWriter stream writer offset None limiter sink ct
            return ()
        }

    let start (ctx: SessionContext) : Task =
        task {
            use transport = RequestTransport.Create(ctx.Http, ctx.Info.Url, ctx.RequestContext)
            let! probe =
                HttpProbe.retry ctx.Settings.MaxRetries (HttpProbe.probeWith transport) ctx.Ct

            let destDir = IO.Path.GetDirectoryName ctx.Info.SavePath

            let dest =
                let candidate = IO.Path.Combine(destDir, probe.FileName)
                let existingChunks = ctx.Store.LoadChunks ctx.Info.Id

                if ctx.FileNameOverride.IsSome || IO.File.Exists ctx.Info.SavePath || not existingChunks.IsEmpty then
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
                                                        downloadRange transport probe chunk writer ctx.Limiter ctx.Sink ct)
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
                        raise (RequestFailure("分块未全部完成", true))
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
                                    transport
                                    probe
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
