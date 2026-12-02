namespace Ray.Engine

open System
open System.IO
open System.Threading
open System.Threading.Tasks

type DiskWriter(path: string, total: int64 option) =
    let directory = Path.GetDirectoryName path

    do
        if not (String.IsNullOrEmpty directory) then
            Directory.CreateDirectory directory |> ignore

    let options = FileOptions.Asynchronous ||| FileOptions.RandomAccess

    let handle =
        if File.Exists path then
            File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read, options)
        else
            File.OpenHandle(
                path,
                FileMode.CreateNew,
                FileAccess.ReadWrite,
                FileShare.Read,
                options,
                preallocationSize = defaultArg total 0L
            )

    do
        match total with
        | Some n when n >= 0L && RandomAccess.GetLength handle < n -> RandomAccess.SetLength(handle, n)
        | _ -> ()

    member _.Path = path

    member _.WriteAsync(offset: int64, data: ReadOnlyMemory<byte>, ct: CancellationToken) = task {
        if data.Length > 0 then
            let needed = offset + int64 data.Length
            let current = RandomAccess.GetLength handle

            if needed > current then
                RandomAccess.SetLength(handle, needed)

            do! RandomAccess.WriteAsync(handle, data, offset, ct)
    }

    member _.SetLength(length: int64) = RandomAccess.SetLength(handle, length)

    member _.Flush() = RandomAccess.FlushToDisk handle

    member _.Dispose() = handle.Dispose()

    interface IDisposable with
        member this.Dispose() = this.Dispose()
