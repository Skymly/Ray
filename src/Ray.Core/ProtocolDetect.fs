namespace Ray.Core

open System

module ProtocolDetect =
    let fromUrl (url: string) =
        let u = url.Trim()

        if u.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase) then
            Torrent
        elif u.EndsWith(".torrent", StringComparison.OrdinalIgnoreCase) then
            Torrent
        elif u.Contains(".m3u8", StringComparison.OrdinalIgnoreCase) then
            Hls
        else
            Http
