namespace Ray.Engine

open System
open System.Diagnostics
open System.Threading
open System.Threading.Tasks

type BandwidthLimiter() =
    let gate = obj ()
    let mutable bytesPerSecond = 0L
    // A reservation owns an exclusive interval on the byte counter. Changing
    // the rate changes how fast that counter advances, including existing debt.
    let mutable reserved = 0.0
    let mutable earned = 0.0
    let mutable generation = 0L
    let mutable last = Stopwatch.GetTimestamp()
    let signal () = TaskCompletionSource<unit>(TaskCreationOptions.RunContinuationsAsynchronously)
    let mutable changed = signal ()
    let mutable account: int64 -> unit = ignore

    let advance () =
        let now = Stopwatch.GetTimestamp()
        earned <- min reserved (earned + Stopwatch.GetElapsedTime(last, now).TotalSeconds * float bytesPerSecond)
        last <- now

    member _.SetAccounting(callback) = account <- callback
    member _.AccountBytes(bytes: int64) = if bytes > 0L then account bytes

    member _.SetLimit(limit: int64 option) =
        lock gate (fun () ->
            let rate = max 0L (defaultArg limit 0L)
            if rate <> bytesPerSecond then
                advance ()
                bytesPerSecond <- rate
                if rate = 0L then
                    generation <- generation + 1L
                    earned <- 0.
                    reserved <- 0.
                let previous = changed
                changed <- signal ()
                previous.SetResult())

    member _.WaitAsync(bytes: int, ct: CancellationToken) = task {
        ct.ThrowIfCancellationRequested()
        if bytes > 0 then
            account (int64 bytes)
            let target, epoch =
                lock gate (fun () ->
                    advance ()
                    if bytesPerSecond > 0L then reserved <- reserved + float bytes
                    reserved, generation)
            let mutable waiting = true
            while waiting do
                ct.ThrowIfCancellationRequested()
                let delay, update =
                    lock gate (fun () ->
                        advance ()
                        if epoch <> generation || bytesPerSecond = 0L || earned >= target then 0, changed.Task
                        else
                            let ms = Math.Ceiling((target - earned) * 1000. / float bytesPerSecond)
                            int (min ms (float Int32.MaxValue)), changed.Task)
                waiting <- delay > 0
                if waiting then
                    try
                        do! update.WaitAsync(TimeSpan.FromMilliseconds(float delay), ct)
                    with :? TimeoutException -> ()
    }
