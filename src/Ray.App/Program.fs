namespace Ray.App

open System
open System.IO
open System.Threading
open Avalonia
open Avalonia.Media
open Ray.Browser
open Ray.Core

module Program =
    let private logCrash (ex: exn) =
        try
            let dir = EngineSettings.appDataDirectory ()
            Directory.CreateDirectory dir |> ignore
            File.AppendAllText(
                Path.Combine(dir, "crash.log"),
                $"{DateTimeOffset.Now:o}{Environment.NewLine}{ex.GetType().FullName}{Environment.NewLine}{ex.StackTrace}{Environment.NewLine}{Environment.NewLine}"
            )
        with _ ->
            ()

    [<EntryPoint; STAThread>]
    let main args =
        AppDomain.CurrentDomain.UnhandledException.Add(fun e ->
            match e.ExceptionObject with
            | :? exn as ex -> logCrash ex
            | _ -> ())

        use instance = new DesktopInstance(EngineSettings.appDataDirectory ())
        if not instance.IsPrimary then 0
        else
            AppBuilder
                .Configure<App>()
                .UsePlatformDetect()
                .WithInterFont()
                .With(FontManagerOptions(FontFallbacks = [| FontFallback(FontFamily = FontFamily("Microsoft YaHei UI")) |]))
                .LogToTrace()
                .StartWithClassicDesktopLifetime(args)
