namespace Ray.Engine

open System
open System.Text.Json

[<CLIMutable>]
type QuotaSnapshot =
    { LimitBytes: int64
      PeriodSeconds: int64
      PeriodStarted: DateTimeOffset
      UsedBytes: int64 }

type TrafficQuota(store: TaskStore, clock: TimeProvider) =
    let sync = obj ()
    let defaults = { LimitBytes = 0L; PeriodSeconds = 86400L; PeriodStarted = clock.GetUtcNow(); UsedBytes = 0L }
    let mutable state =
        try
            store.ReadPreference "traffic.quota"
            |> Option.map (fun text -> JsonSerializer.Deserialize<QuotaSnapshot> text)
            |> Option.filter (fun value -> not (isNull (box value)) && value.PeriodSeconds > 0L && value.LimitBytes >= 0L && value.UsedBytes >= 0L)
            |> Option.defaultValue defaults
        with _ -> defaults
    let save () = store.WritePreference("traffic.quota", JsonSerializer.Serialize state)
    let exhausted () = state.LimitBytes > 0L && state.UsedBytes >= state.LimitBytes
    member _.Snapshot = lock sync (fun () -> state)
    member _.Exhausted = lock sync exhausted
    member _.Configure(limit: int64, period: TimeSpan) =
        if limit < 0L || period.TotalSeconds < 1. || period.TotalDays > 366. then
            invalidArg "quota" "配额不能为负数；周期范围为 1 秒至 366 天"
        lock sync (fun () ->
            state <- { state with LimitBytes = limit; PeriodSeconds = int64 period.TotalSeconds }
            save ())
    member _.Account(bytes: int64) =
        lock sync (fun () ->
            if state.LimitBytes <= 0L || bytes <= 0L then false
            else
                let wasExhausted = exhausted ()
                state <- { state with UsedBytes = state.UsedBytes + min bytes (Int64.MaxValue - state.UsedBytes) }
                save ()
                not wasExhausted && exhausted ())
    member _.AdvancePeriod() =
        lock sync (fun () ->
            let elapsed = (clock.GetUtcNow() - state.PeriodStarted).TotalSeconds
            if elapsed >= float state.PeriodSeconds then
                let periods = Math.Floor(elapsed / float state.PeriodSeconds)
                state <- { state with PeriodStarted = state.PeriodStarted.AddSeconds(periods * float state.PeriodSeconds); UsedBytes = 0L }
                save ()
                true
            else false)
