namespace Ray.Http

open System
open System.Buffers.Binary
open System.IO
open System.Net
open System.Net.Http
open System.Text
open System.Threading
open System.Threading.Tasks
open Ray.Core

type ZipEntryPreview =
    { Path: string
      Size: int64
      CompressedSize: int64 }

module ZipPreview =
    let private invalid message = raise (InvalidDataException message)
    let private word (bytes: byte[]) offset = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(offset, 2))
    let private dword (bytes: byte[]) offset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(offset, 4))

    let private preview total (read: int64 -> int -> Task<byte[]>) = task {
        if total < 22L then invalid "文件不是有效的 ZIP：缺少目录结束记录"
        let tailSize = int (min total 65557L)
        let tailStart = total - int64 tailSize
        let! tail = read tailStart tailSize
        let mutable endRecord = -1
        for offset in (tail.Length - 22) .. -1 .. 0 do
            if endRecord < 0 && dword tail offset = 0x06054b50u && offset + 22 + int (word tail (offset + 20)) = tail.Length then
                endRecord <- offset
        if endRecord < 0 then invalid "ZIP 已损坏或缺少目录结束记录"
        if word tail (endRecord + 4) <> 0us || word tail (endRecord + 6) <> 0us then
            invalid "暂不支持分卷 ZIP 预览"
        let count = int (word tail (endRecord + 10))
        let directorySize = int64 (dword tail (endRecord + 12))
        let directoryStart = int64 (dword tail (endRecord + 16))
        if count = 65535 || directorySize = int64 UInt32.MaxValue || directoryStart = int64 UInt32.MaxValue then
            invalid "暂不支持 ZIP64 目录预览"
        if count <> int (word tail (endRecord + 8)) || directorySize > 32L * 1024L * 1024L
           || directoryStart + directorySize > tailStart + int64 endRecord then
            invalid "ZIP 目录范围无效或超过 32 MiB 预览上限"
        let! directory =
            if directoryStart >= tailStart then
                Task.FromResult(tail[int (directoryStart - tailStart) .. int (directoryStart - tailStart + directorySize) - 1])
            else read directoryStart (int directorySize)
        Encoding.RegisterProvider CodePagesEncodingProvider.Instance
        let entries = ResizeArray<ZipEntryPreview>()
        let mutable offset = 0
        for _ in 1 .. count do
            if offset + 46 > directory.Length || dword directory offset <> 0x02014b50u then
                invalid "ZIP 中央目录已损坏"
            let nameLength = int (word directory (offset + 28))
            let extraLength = int (word directory (offset + 30))
            let commentLength = int (word directory (offset + 32))
            let finish = offset + 46 + nameLength + extraLength + commentLength
            if nameLength = 0 || finish > directory.Length then invalid "ZIP 文件名或目录长度无效"
            let size = dword directory (offset + 24)
            let compressed = dword directory (offset + 20)
            if size = UInt32.MaxValue || compressed = UInt32.MaxValue then invalid "暂不支持 ZIP64 文件大小预览"
            let flags = word directory (offset + 8)
            let encoding = if flags &&& 0x0800us <> 0us then Encoding.UTF8 else Encoding.GetEncoding 437
            entries.Add
                { Path = encoding.GetString(directory, offset + 46, nameLength)
                  Size = int64 size
                  CompressedSize = int64 compressed }
            offset <- finish
        if offset <> directory.Length then invalid "ZIP 中央目录包含无法解析的数据"
        return List.ofSeq entries
    }

    let private protect (work: unit -> Task<ZipEntryPreview list>) = task {
        try
            let! entries = work ()
            return Ok entries
        with
        | :? OperationCanceledException as error -> return raise error
        | :? InvalidDataException as error -> return Error error.Message
        | RequestFailure(message, _) -> return Error message
        | :? IOException -> return Error "无法读取 ZIP 文件或服务器响应不完整"
        | _ -> return Error "ZIP 无法预览，请检查地址、文件和访问权限"
    }

    let local (path: string) (ct: CancellationToken) =
        protect (fun () -> task {
            use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 4096, true)
            return! preview stream.Length (fun offset length -> task {
                let bytes = Array.zeroCreate<byte> length
                stream.Position <- offset
                do! stream.ReadExactlyAsync(bytes.AsMemory(), ct)
                return bytes
            })
        })

    let remote (http: HttpClient) url context (ct: CancellationToken) =
        protect (fun () -> task {
            use transport = RequestTransport.Create(http, url, context)
            let! probe = HttpProbe.probeWith transport ct
            if not probe.AcceptRanges || probe.Total.IsNone then
                invalid "服务器不支持 Range 目录读取，请下载完成后使用本地 ZIP 预览"
            return! preview probe.Total.Value (fun offset length -> task {
                if length = 0 then return [||]
                else
                    let last = offset + int64 length - 1L
                    let! result = transport.Get(probe.Uri, Some(Headers.RangeHeaderValue(offset, last)), ct,
                                                allowSensitive = probe.CanSendSensitive, ?ifRange = probe.Validator)
                    use response = result.Response
                    DownloadResponse.ensureSuccess response
                    let range = response.Content.Headers.ContentRange
                    if response.StatusCode <> HttpStatusCode.PartialContent || isNull range || not range.HasRange || not range.HasLength
                       || range.From.Value <> offset || range.To.Value <> last || range.Length.Value <> probe.Total.Value
                       || (probe.Validator.IsSome && HttpProbe.validator response <> probe.Validator) then
                        invalid "ZIP 源已变化或服务器返回了无效区间，请重新预览"
                    use! stream = response.Content.ReadAsStreamAsync ct
                    let bytes = Array.zeroCreate<byte> length
                    do! stream.ReadExactlyAsync(bytes.AsMemory(), ct)
                    return bytes
            })
        })
