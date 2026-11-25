namespace Ray.Torrent

open System
open System.Collections.Generic
open MonoTorrent

module Trackers =
    /// MonoTorrent 3.0.2 TrackerManager double-completes a ReusableTask when
    /// a magnet carries dozens of trackers. 16 stays under "dozens" while
    /// leaving room for the magnet's own trackers plus a few extras.
    let maxAnnounce = 16

    /// Long-lived, broadly reachable trackers. The runtime list fetched by
    /// TrackerList supplements these; cold/old swarms benefit from the wider
    /// announce surface. Ordered roughly by reachability, UDP first.
    let extra =
        [| "udp://tracker.opentrackr.org:1337/announce"
           "udp://open.stealth.si:80/announce"
           "udp://tracker.openbittorrent.com:6969/announce"
           "udp://exodus.desync.com:6969/announce"
           "udp://tracker.torrent.eu.org:451/announce"
           "udp://tracker.tiny-vps.com:6969/announce"
           "udp://tracker.dler.org:6969/announce"
           "udp://tracker1.mirrorxpro.org:2710/announce"
           "udp://tracker2.mirrorxpro.org:2710/announce"
           "udp://bt1.archive.org:6969/announce"
           "udp://bt2.archive.org:6969/announce"
           "udp://tracker.bittorrent.com:6969/announce"
           "http://tracker.openbittorrent.com:80/announce"
           "http://tracker.dler.org:6969/announce"
           "http://tracker.gbitt.info:80/announce"
           "https://tracker.gbitt.info:443/announce"
           "https://tracker.tamersunion.org:443/announce" |]

    let private deadHosts =
        HashSet<string>(
            [| "9.rarbg.com"
               "9.rarbg.me"
               "12.rarbg.me"
               "rarbg.com"
               "rarbg.to"
               "rarbg.me"
               "tracker.publicbt.com"
               "publicbt.com"
               "open.demonii.com"
               "tracker.istole.it"
               "tracker.ccc.de"
               "torrent.gresille.org"
               "glotorrents.pw"
               "tracker.ex.ua"
               "tracker.coppersurfer.tk"
               "tracker.leechers-paradise.org"
               "tracker.internetwarriors.net"
               "mgtracker.org"
               "eddie4.nl"
               "www.eddie4.nl"
               "shadowshq.yi.org"
               "tracker.vanitycore.co"
               "tracker.city9x.com"
               "retracker.mgts.by"
               "fxtt.ru"
               "agusiq-torrents.pl"
               "torrentsmd.me"
               "open.nyaatorrents.info"
               "tracker.blucd.org"
               "bluraycd.wicp.net"
               "tracker.trackerfix.com"
               "tracker.bittorrent.am"
               "share.camoe.cn"
               "tracker.tfile.me"
               "tracker.mightynova.com"
               "pow7.com"
               "tracker.pow7.com"
               "bt2.careland.com.cn"
               "tracker2.wasabii.com.tw"
               "t.nyaatracker.com"
               "62.212.85.66" |],
            StringComparer.OrdinalIgnoreCase
        )

    let keyOf (url: string) =
        match Uri.TryCreate(url, UriKind.Absolute) with
        | true, uri ->
            match uri.Scheme.ToLowerInvariant() with
            | "udp"
            | "http"
            | "https" as scheme ->
                let host = uri.IdnHost.ToLowerInvariant()

                if String.IsNullOrEmpty host then
                    None
                else
                    let port =
                        if uri.Port > 0 then
                            uri.Port
                        elif scheme = "http" then
                            80
                        elif scheme = "https" then
                            443
                        else
                            -1

                    if port < 0 then None else Some(struct (scheme, host, port))
            | _ -> None
        | _ -> None

    let sanitize (urls: seq<string>) =
        let seen = HashSet<struct (string * string * int)>()
        let kept = ResizeArray<string>(maxAnnounce)

        for url in urls do
            if kept.Count < maxAnnounce then
                match keyOf url with
                | Some(struct (_, host, _) as key) when not (deadHosts.Contains host) && seen.Add key ->
                    kept.Add url
                | _ -> ()

        kept.ToArray()

    let missing (candidates: seq<string>) (existing: seq<string>) =
        let seen = HashSet<struct (string * string * int)>()

        for url in existing do
            match keyOf url with
            | Some key -> seen.Add key |> ignore
            | None -> ()

        [| for url in candidates do
               match keyOf url with
               | Some key when seen.Add key -> url
               | _ -> () |]

    let sanitizeMagnetWith (extraTrackers: string seq) (link: MagnetLink) =
        // Magnet's own trackers first (the publisher picked them for a reason),
        // then runtime-fetched trackers, then the hard-coded extras, all
        // capped to maxAnnounce by sanitize. Keeping the total small avoids
        // MonoTorrent 3.0.2's TrackerManager ReusableTask double-complete bug.
        MagnetLink(
            link.InfoHashes,
            link.Name,
            sanitize (Seq.append link.AnnounceUrls (Seq.append extraTrackers extra)),
            link.Webseeds,
            link.Size
        )

    let sanitizeMagnet (link: MagnetLink) = sanitizeMagnetWith [] link
