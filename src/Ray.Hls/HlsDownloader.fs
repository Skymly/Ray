namespace Ray.Hls

open System
open System.IO
open System.Security.Cryptography
open System.Threading
open System.Threading.Tasks
open Ray.Core
open Ray.Engine
open Ray.Http

module HlsDownload =
    let private ivFromSequence (seq: int64) =
        let iv = Array.zeroCreate 16
        let bytes = BitConverter.GetBytes seq

        if BitConverter.IsLittleEndian then
            Array.Reverse bytes

        Array.Copy(bytes, 0, iv, 8, 8)
        iv

    let private decrypt (enc: Encryption) (keyCache: Collections.Generic.Dictionary<string, byte[]>) (http: Net.Http.HttpClient) (ct: Threading.CancellationToken) (data: byte[]) (sequence: int64) = task {
        match enc with
        | Unencrypted -> return data
        | Aes128(uri, iv) ->
            let! key =
                task {
                    match keyCache.TryGetValue uri with
                    | true, k -> return k
                    | false, _ ->
                        let bytes = http.GetByteArrayAsync(uri, ct)
                        let! k = bytes
                        keyCache[uri] <- k
                        return k
                }

            let ivBytes = defaultArg iv (ivFromSequence sequence)
            use aes = Aes.Create()
            aes.Mode <- CipherMode.CBC
            aes.Padding <- PaddingMode.PKCS7
            aes.Key <- key
            aes.IV <- ivBytes
            use dec = aes.CreateDecryptor()
            return dec.TransformFinalBlock(data, 0, data.Length)
    }

    let private fetchPlaylist (http: Net.Http.HttpClient) (uri: Uri) (ct: Threading.CancellationToken) = task {
        let! text = http.GetStringAsync(uri, ct)

        match Playlist.parse text uri with
        | Error e -> return failwith e
        | Ok kind -> return kind
    }

    let start (ctx: SessionContext) : Task =
        task {
            let root = Uri ctx.Info.Url
            let! first = fetchPlaylist ctx.Http root ctx.Ct

            let! media, mediaUri =
                task {
                    match first with
                    | Master variants ->
                        let best =
                            variants
                            |> List.maxBy (fun v -> v.Bandwidth)

                        let! second = fetchPlaylist ctx.Http best.Uri ctx.Ct

                        match second with
                        | Media m -> return m, best.Uri
                        | Master _ -> return failwith "嵌套 master playlist 不受支持"
                    | Media m -> return m, root
                }

            if not media.Ended then
                failwith "暂不支持 HLS Live（缺少 EXT-X-ENDLIST）"

            let fileName =
                let fromUrl = FileNames.fromUrl (string mediaUri)

                if fromUrl.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase) then
                    Path.ChangeExtension(fromUrl, ".ts")
                else
                    fromUrl

            let dest = Path.Combine(Path.GetDirectoryName ctx.Info.SavePath, fileName)
            ctx.Sink.SetFileName fileName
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

            Directory.CreateDirectory(Path.GetDirectoryName dest) |> ignore

            let slots: TaskCompletionSource<byte[]>[] =
                Array.init items.Length (fun _ -> TaskCompletionSource<byte[]>())

            let keyCache = Collections.Generic.Dictionary<string, byte[]>()
            let workerCount = min ctx.Settings.ConnectionsPerTask (max 1 items.Length)
            ctx.Sink.SetConnections workerCount
            let mutable nextIndex = 0

            let worker () = task {
                let mutable looping = true

                while looping do
                    let i = Interlocked.Increment &nextIndex - 1

                    if i >= items.Length then
                        looping <- false
                    else
                        let seg = items[i]
                        do! ctx.Gate.WaitAsync ctx.Ct

                        try
                            try
                                let! raw =
                                    HttpProbe.retry
                                        ctx.Settings.MaxRetries
                                        (fun ct -> HttpDownload.fetchBytes ctx.Http ctx.Limiter ctx.Sink seg.Uri ct)
                                        ctx.Ct

                                let! plain = decrypt seg.Encryption keyCache ctx.Http ctx.Ct raw seg.Sequence
                                slots[i].TrySetResult plain |> ignore
                            with ex ->
                                slots[i].TrySetException ex |> ignore
                                raise ex
                        finally
                            ctx.Gate.Release() |> ignore
            }

            let workers = Array.init workerCount (fun _ -> worker () :> Task)

            use writer = new DiskWriter(dest, None)
            let mutable offset = 0L

            let writeTask = task {
                for i in 0 .. items.Length - 1 do
                    let! data = slots[i].Task.WaitAsync ctx.Ct
                    do! writer.WriteAsync(offset, ReadOnlyMemory data, ctx.Ct)
                    offset <- offset + int64 data.Length
                    ctx.Sink.SetTotal offset
            }

            try
                do! Task.WhenAll(Array.append workers [| writeTask :> Task |])
            finally
                ctx.Sink.SetConnections 0
        }
        :> Task
