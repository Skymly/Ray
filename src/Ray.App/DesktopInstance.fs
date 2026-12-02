namespace Ray.App

open System
open System.IO.MemoryMappedFiles
open System.Runtime.InteropServices
open System.Security.Principal
open System.Threading
open Ray.Browser

module private Foreground =
    [<DllImport("user32.dll")>]
    extern bool AllowSetForegroundWindow(int processId)

/// The event exists before the mutex is acquired. A launch during startup thus
/// leaves a signal for the UI thread even before the main window exists.
type DesktopInstance(directory: string) =
    static let name directory =
        use user = WindowsIdentity.GetCurrent()
        Bridge.pipeName directory + "." + user.User.Value + ".desktop"

    let name = name directory
    let signal = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".wake")
    let processId = MemoryMappedFile.CreateOrOpen(name + ".owner", 4L)
    let view = processId.CreateViewAccessor()
    let mutex = new Mutex(false, name)
    let owns =
        try mutex.WaitOne 0
        with :? AbandonedMutexException -> true

    do
        if owns then view.Write(0L, Environment.ProcessId)
        else
            let owner = view.ReadInt32(0L)
            if owner > 0 then Foreground.AllowSetForegroundWindow(owner) |> ignore
            signal.Set() |> ignore

    member _.IsPrimary = owns

    static member Listen(directory, wake: unit -> unit) =
        let handle = EventWaitHandle.OpenExisting(name directory + ".wake")
        let wait = ThreadPool.RegisterWaitForSingleObject(handle, WaitOrTimerCallback(fun _ _ -> wake ()), null, -1, false)
        { new IDisposable with
            member _.Dispose() =
                wait.Unregister(null) |> ignore
                handle.Dispose() }

    interface IDisposable with
        member _.Dispose() =
            if owns then mutex.ReleaseMutex()
            mutex.Dispose()
            view.Dispose()
            processId.Dispose()
            signal.Dispose()
