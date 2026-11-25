namespace Ray.App

open System
open System.IO
open Avalonia
open Ray.Core

module Program =
    let private logCrash (ex: exn) =
        try
            let dir = EngineSettings.appDataDirectory ()
            Directory.CreateDirectory dir |> ignore
            File.AppendAllText(Path.Combine(dir, "crash.log"), $"{DateTimeOffset.Now:o}{Environment.NewLine}{ex}{Environment.NewLine}{Environment.NewLine}")
        with _ ->
            ()

    [<EntryPoint>]
    let main args =
        AppDomain.CurrentDomain.UnhandledException.Add(fun e ->
            match e.ExceptionObject with
            | :? exn as ex -> logCrash ex
            | _ -> ())

        AppBuilder
            .Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace()
            .StartWithClassicDesktopLifetime(args)
