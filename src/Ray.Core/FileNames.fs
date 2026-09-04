namespace Ray.Core

open System
open System.IO

module FileNames =
    let private reserved =
        let numbered =
            [ 1..9 ]
            |> List.collect (fun i -> [ $"COM{i}"; $"LPT{i}" ])

        set (
            "CON" :: "PRN" :: "AUX" :: "NUL" :: numbered
            |> List.map (fun s -> s.ToUpperInvariant())
        )

    let sanitize (name: string) =
        let normalized = name.Replace('/', Path.DirectorySeparatorChar)
        let baseName =
            try
                Path.GetFileName normalized
            with _ ->
                name

        let cleaned =
            baseName.ToCharArray()
            |> Array.map (fun c ->
                if c = char 0 || Array.contains c (Path.GetInvalidFileNameChars()) then
                    '_'
                else
                    c)
            |> String

        let trimmed = cleaned.Trim().TrimEnd('.')
        let fallback = if String.IsNullOrWhiteSpace trimmed then "download" else trimmed
        let stem = Path.GetFileNameWithoutExtension fallback
        let ext = Path.GetExtension fallback

        let safeStem =
            if reserved.Contains(stem.ToUpperInvariant()) then "_" + stem else stem

        let combined = safeStem + ext
        let maxLen = 200

        if combined.Length <= maxLen then
            combined
        else
            let keepExt = if ext.Length < 20 then ext else ""
            combined.Substring(0, maxLen - keepExt.Length) + keepExt

    let private magnetValue (url: string) (key: string) =
        let marker = key + "="

        let rec find start =
            let i = url.IndexOf(marker, start, StringComparison.OrdinalIgnoreCase)

            if i < 0 then
                None
            elif i = 0 || url[i - 1] = '?' || url[i - 1] = '&' then
                let vStart = i + marker.Length
                let vEnd = url.IndexOfAny([| '&'; '#' |], vStart)
                let raw =
                    if vEnd < 0 then url.Substring vStart else url.Substring(vStart, vEnd - vStart)

                Some raw
            else
                find (i + marker.Length)

        find 0

    let magnetDisplayName (url: string) =
        match magnetValue url "dn" with
        | None
        | Some "" -> None
        | Some raw ->
            try
                let decoded = Uri.UnescapeDataString(raw.Replace('+', ' '))

                if String.IsNullOrWhiteSpace decoded then
                    None
                else
                    Some(sanitize decoded)
            with _ ->
                None

    let magnetSize (url: string) =
        match magnetValue url "xl" with
        | None -> None
        | Some raw ->
            match Int64.TryParse raw with
            | true, n when n > 0L -> Some n
            | _ -> None

    let fromUrl (url: string) =
        try
            let uri = Uri(url)

            if uri.Scheme = "magnet" then
                magnetDisplayName url |> Option.defaultValue "magnet-download"
            else
                let last = uri.AbsolutePath.Split('/') |> Array.last
                let decoded = Uri.UnescapeDataString last
                sanitize (if String.IsNullOrWhiteSpace decoded then "download" else decoded)
        with _ ->
            "download"

    let uniquePath (path: string) =
        if not (File.Exists path) then
            path
        else
            let dir = Path.GetDirectoryName path
            let stem = Path.GetFileNameWithoutExtension path
            let ext = Path.GetExtension path

            let rec loop n =
                let candidate = Path.Combine(dir, $"{stem} ({n}){ext}")
                if File.Exists candidate then loop (n + 1) else candidate

            loop 1
