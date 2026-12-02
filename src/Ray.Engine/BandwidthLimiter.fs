namespace Ray.Engine

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks

type BandwidthLimiter() =
    let gate = obj ()
    let mutable bytesPerSecond = 0L
    let mutable available = 0.0
    let mutable last = Stopwatch.GetTimestamp()
    let mutable account: int64 -> unit = ignore

    member _.SetAccounting(callback) = account <- callback
    member _.AccountBytes(bytes: int64) = if bytes > 0L then account bytes

    member _.SetLimit(limit: int64 option) =
        lock gate (fun () ->
            bytesPerSecond <- defaultArg limit 0L
            available <- float bytesPerSecond)

    member _.WaitAsync(bytes: int, ct: CancellationToken) = task {
        if bytes > 0 then account (int64 bytes)
        ct.ThrowIfCancellationRequested()
        if bytesPerSecond <= 0L || bytes <= 0 then
            return ()
        else
            let mutable waitMs = 0

            lock gate (fun () ->
                let now = Stopwatch.GetTimestamp()
                let elapsed = float (now - last) / float Stopwatch.Frequency
                last <- now
                available <- min (float bytesPerSecond) (available + elapsed * float bytesPerSecond)
                let need = float bytes

                if available >= need then
                    available <- available - need
                    waitMs <- 0
                else
                    let deficit = need - available
                    available <- 0.0
                    waitMs <- int (deficit / float bytesPerSecond * 1000.0) |> max 1)

            if waitMs > 0 then
                do! Task.Delay(waitMs, ct)
    }
