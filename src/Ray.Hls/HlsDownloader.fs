namespace Ray.Hls

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Ray.Core
open Ray.Engine
open Ray.Http

module HlsDownload =
    let private readLimited (response: HttpResponseMessage) maxBytes (ct: CancellationToken) = task {
        DownloadResponse.ensureSuccess response
        use! stream = response.Content.ReadAsStreamAsync ct
        use output = new MemoryStream()
        let buffer = Array.zeroCreate (min (maxBytes + 1) 16384)
        let mutable reading = true

        while reading do
            let! bytesRead = stream.ReadAsync(buffer.AsMemory(), ct)
            if output.Length + int64 bytesRead > int64 maxBytes then
                raise (RequestFailure("HLS 播放列表或密钥大小超出限制", false))

            reading <- bytesRead > 0
            output.Write(buffer, 0, bytesRead)

        return output.ToArray()
    }

    let private ivFromSequence (seq: int64) =
        let iv = Array.zeroCreate 16
        let bytes = BitConverter.GetBytes seq

        if BitConverter.IsLittleEndian then
            Array.Reverse bytes

        Array.Copy(bytes, 0, iv, 8, 8)
        iv

    let private decrypt (enc: Encryption) getKey (data: byte[]) (sequence: int64) = task {
        match enc with
        | Unencrypted -> return data
        | Aes128(uri, iv) ->
            let! (key: byte[]) = getKey uri
            let ivBytes = defaultArg iv (ivFromSequence sequence)
            use aes = Aes.Create()
            aes.Mode <- CipherMode.CBC
            aes.Padding <- PaddingMode.PKCS7
            aes.Key <- key
            aes.IV <- ivBytes
            use dec = aes.CreateDecryptor()
            let decrypted =
                try
                    dec.TransformFinalBlock(data, 0, data.Length)
                with :? CryptographicException ->
                    raise (RequestFailure("无法解密 HLS AES-128 片段", false))

            return decrypted
    }

    let private fetchText (transport: RequestTransport) (uri: Uri) allowSensitive (ct: CancellationToken) = task {
        let! result = transport.Get(uri, None, ct, allowSensitive = allowSensitive)
        use response = result.Response
        let! bytes = readLimited response 1_048_576 ct
        let text =
            try
                UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF')
            with :? DecoderFallbackException ->
                raise (RequestFailure("HLS 播放列表编码无效", false))

        return result.Uri, result.CanSendSensitive, text
    }

    let inspect (http: HttpClient) (url: string) (context: RequestContext) (ct: CancellationToken) = task {
        use transport = RequestTransport.Create(http, url, context)
        let! uri, _, text = fetchText transport transport.Origin true ct
        return uri, text
    }

    let private fetchPlaylist transport uri allowSensitive ct = task {
        let! effective, canSendSensitive, text = fetchText transport uri allowSensitive ct
        let parsed =
            try
                Playlist.parse text effective
            with :? UriFormatException ->
                raise (RequestFailure("HLS 播放列表包含无效的资源地址", false))

        match parsed with
        | Error message -> return raise (RequestFailure(message, false))
        | Ok kind -> return effective, canSendSensitive, kind, text
    }

    let start (ctx: SessionContext) : Task =
        task {
            use transport = RequestTransport.Create(ctx.Http, ctx.Info.Url, ctx.RequestContext)
            let! root, rootCanSendSensitive, first, firstText = fetchPlaylist transport transport.Origin true ctx.Ct

            let! media, mediaUri, mediaCanSendSensitive, playlistText =
                task {
                    let selected = RequestContext.tryHttpUri ctx.RequestContext.HlsVariantUrl

                    match first with
                    | Master variants ->
                        let variant =
                            match selected with
                            | None -> variants |> List.maxBy (fun v -> v.Bandwidth)
                            | Some target ->
                                variants
                                |> List.tryFind (fun variant -> variant.Uri = target)
                                |> Option.defaultWith (fun () -> raise (RequestFailure("所选清晰度已不在 HLS 播放列表中", false)))

                        let! effective, canSendSensitive, second, secondText =
                            fetchPlaylist transport variant.Uri rootCanSendSensitive ctx.Ct

                        match second with
                        | Media m -> return m, effective, canSendSensitive, secondText
                        | Master _ -> return raise (RequestFailure("暂不支持嵌套 HLS 主播放列表", false))
                    | Media _ when selected.IsSome ->
                        return raise (RequestFailure("HLS 主播放列表已变更，无法使用所选清晰度", false))
                    | Media m -> return m, root, rootCanSendSensitive, firstText
                }

            if not media.Ended then
                raise (RequestFailure("暂不支持 HLS 直播或尚未结束的流（缺少 EXT-X-ENDLIST）", false))

            let dest =
                if ctx.FileNameOverride.IsSome || File.Exists ctx.Info.SavePath then
                    ctx.Info.SavePath
                else
                    let fromUrl = FileNames.fromUrl (string mediaUri)
                    let extension = if media.MapUri.IsSome then ".mp4" else ".ts"
                    let fileName = Path.ChangeExtension(fromUrl, extension)
                    ctx.ResolveDestination fileName

            ctx.Sink.SetFileName(Path.GetFileName dest)
            ctx.Sink.SetSavePath dest

            let items =
                [ match media.MapUri with
                  | Some uri ->
                      { Uri = uri
                        Duration = 0.0
                        Encryption = Unencrypted
                        Sequence = 0L }
                  | None -> ()
                  yield! media.Segments ]

            use writer = new DiskWriter(dest, None)
            use stop = CancellationTokenSource.CreateLinkedTokenSource(ctx.Ct)
            let ct = stop.Token
            let keyCache = ConcurrentDictionary<string, Lazy<Task<byte[]>>>()

            let getKey uri =
                keyCache.GetOrAdd(uri, fun uri -> lazy (
                    HttpProbe.retry ctx.Settings.MaxRetries (fun ct -> task {
                        let! result = transport.Get(Uri uri, None, ct, allowSensitive = mediaCanSendSensitive)
                        use response = result.Response
                        let! key = readLimited response 16 ct
                        if key.Length <> 16 then
                            raise (RequestFailure("HLS AES-128 密钥长度无效", false))

                        return key
                    }) ct)).Value

            let segments = Array.ofList items
            let window = min segments.Length (max 1 ctx.Settings.ConnectionsPerTask)
            let fingerprint =
                // The playlist itself can move while its resolved media resources stay identical.
                use hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256)
                let append (text: string) =
                    let bytes = Encoding.UTF8.GetBytes text
                    hash.AppendData(BitConverter.GetBytes(bytes.Length))
                    hash.AppendData bytes
                append playlistText
                for segment in segments do
                    append segment.Uri.AbsoluteUri
                    match segment.Encryption with Aes128(key, _) -> append key | Unencrypted -> ()
                Convert.ToHexString(hash.GetHashAndReset())
            let completed, length =
                ctx.Store.LoadHlsCheckpoint(ctx.Info.Id, fingerprint)
                |> Option.filter (fun (count, length) ->
                    count >= 0 && count <= segments.Length && length >= 0L && length <= FileInfo(dest).Length)
                |> Option.defaultValue (0, 0L)
            // Reset the checkpoint before truncation so a crash cannot revive an old prefix.
            ctx.Store.SaveHlsCheckpoint(ctx.Info.Id, fingerprint, completed, length)
            writer.SetLength length
            let mutable offset = length
            let report count =
                if count > 0 then
                    let estimate = int64 (decimal offset * decimal segments.Length / decimal count)
                    ctx.Sink.SetTotal estimate
                ctx.Sink.SetDownloaded offset
            report completed

            let fetch (seg: Segment) = task {
                do! ctx.Gate.WaitAsync ct
                try
                    let! raw =
                        HttpProbe.retry ctx.Settings.MaxRetries
                            (HttpDownload.fetchBytes transport mediaCanSendSensitive ctx.Limiter seg.Uri) ct
                    return! decrypt seg.Encryption getKey raw seg.Sequence
                finally
                    ctx.Gate.Release() |> ignore
            }

            let pending = Queue<Task<byte[]>>()
            let mutable next = completed
            let fillWindow () =
                while next < segments.Length && pending.Count < window do
                    pending.Enqueue(fetch segments[next])
                    next <- next + 1

            ctx.Sink.SetConnections(min window (segments.Length - completed))
            try
                try
                    fillWindow ()
                    for index in completed .. segments.Length - 1 do
                        let! data = pending.Dequeue()
                        do! writer.WriteAsync(offset, ReadOnlyMemory data, ct)
                        writer.Flush()
                        offset <- offset + int64 data.Length
                        ctx.Store.SaveHlsCheckpoint(ctx.Info.Id, fingerprint, index + 1, offset)
                        report (index + 1)
                        fillWindow ()
                with error ->
                    stop.Cancel()
                    try
                        do! Task.WhenAll(pending |> Seq.cast<Task>)
                    with _ -> ()
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw error
            finally
                ctx.Sink.SetConnections 0
        }
        :> Task
