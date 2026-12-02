namespace Ray.App

open System
open System.Runtime.InteropServices
open System.Threading.Tasks
open Avalonia.Controls
open Ray.Core

type ClipboardHistory() =
    let mutable last = ""
    let normalize text = Links.parse text |> String.concat "\n"
    member _.Suppress(text) = last <- normalize text
    member _.Observe(text) =
        let value = normalize text
        if value = last then None
        else
            last <- value
            if value = "" then None else Some value

module private ClipboardNative =
    [<DllImport("user32.dll")>]
    extern bool AddClipboardFormatListener(nativeint window)
    [<DllImport("user32.dll")>]
    extern bool RemoveClipboardFormatListener(nativeint window)

type ClipboardWatcher(window: Window, initialEnabled: bool, read: unit -> Task<string option>) =
    let changes = Event<string>()
    let history = ClipboardHistory()
    let mutable handle = 0n
    let mutable enabled = initialEnabled
    let mutable registered = false
    let mutable reading = false
    let mutable pending = false
    let mutable closed = false
    let readLatest () = task {
        if not reading then
            reading <- true
            try
                while pending && enabled && not closed do
                    pending <- false
                    try
                        let! text = read ()
                        if enabled && not closed then
                            text |> Option.bind history.Observe |> Option.iter changes.Trigger
                    with _ -> ()
            finally reading <- false
    }
    let hook =
        Win32Properties.CustomWndProcHookCallback(fun _ message _ _ _ ->
            if message = 0x031Du && enabled && not closed then
                pending <- true
                readLatest () |> ignore
            0n)
    let register () =
        if handle <> 0n && OperatingSystem.IsWindows() then
            if enabled && not registered then registered <- ClipboardNative.AddClipboardFormatListener handle
            elif not enabled && registered then
                ClipboardNative.RemoveClipboardFormatListener handle |> ignore
                registered <- false
    do
        window.Opened.Add(fun _ ->
            if OperatingSystem.IsWindows() then
                let platform = window.TryGetPlatformHandle()
                if not (isNull platform) && platform.HandleDescriptor = "HWND" then
                    handle <- platform.Handle
                    Win32Properties.AddWndProcHookCallback(window, hook)
                    register ())
        window.Closed.Add(fun _ ->
            closed <- true
            if registered then ClipboardNative.RemoveClipboardFormatListener handle |> ignore
            if handle <> 0n then Win32Properties.RemoveWndProcHookCallback(window, hook))
    member _.Changed = changes.Publish
    member _.Suppress(text) = history.Suppress text
    member _.SetEnabled(value) =
        enabled <- value
        register ()
