namespace Ray.App

open System
open System.Diagnostics
open System.IO

module Shell =
    let openPath (path: string) =
        if String.IsNullOrWhiteSpace path then
            ()
        elif File.Exists path || Directory.Exists path then
            try
                Process.Start(ProcessStartInfo(fileName = path, UseShellExecute = true))
                |> ignore
            with _ ->
                ()

    let reveal (path: string) =
        try
            if File.Exists path then
                Process.Start(
                    ProcessStartInfo(fileName = "explorer.exe", Arguments = $"/select,\"{path}\"", UseShellExecute = true)
                )
                |> ignore
            elif Directory.Exists path then
                openPath path
            else
                let dir = Path.GetDirectoryName path

                if not (String.IsNullOrEmpty dir) && Directory.Exists dir then
                    openPath dir
        with _ ->
            ()
