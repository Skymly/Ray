namespace Ray.Core

open System

module ProtocolDetect =
    let fromUrl (url: string) =
        let u = url.Trim()

        if u.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase) then
            Ftp
        elif u.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) then
            Torrent
        elif u.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) then
            Torrent
        elif u.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) then
            Hls
        else
            Http

module Links =
    let looksLikeSource (s: string) =
        let u = s.Trim()

        if String.IsNullOrWhiteSpace u then
            false
        elif u.StartsWith("http://", StringComparison.OrdinalIgnoreCase) then
            true
        elif u.StartsWith("https://", StringComparison.OrdinalIgnoreCase) then
            true
        elif u.StartsWith("ftp://", StringComparison.OrdinalIgnoreCase) then
            true
        elif u.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) then
            true
        elif u.StartsWith("file:", StringComparison.OrdinalIgnoreCase) then
            true
        elif u.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) then
            true
        else
            false

    let parse (text: string) =
        if String.IsNullOrWhiteSpace text then
            [||]
        else
            text.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
            |> Array.map (fun s -> s.Trim())
            |> Array.filter looksLikeSource
            |> Array.distinct

    let sources (text: string) =
        let parsed = parse text

        if parsed.Length > 0 then
            parsed
        else
            let trimmed = if isNull text then "" else text.Trim()
            if trimmed = "" then [||] else [| trimmed |]
