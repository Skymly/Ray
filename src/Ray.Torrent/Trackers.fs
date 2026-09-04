namespace Ray.Torrent

open System
open System.Collections.Generic
open MonoTorrent

module Trackers =
    /// MonoTorrent 3.0.2 TrackerManager double-completes a ReusableTask when
    /// a magnet carries dozens of trackers. Keep the magnet list small.
    let maxAnnounce = 8

    let extra =
        [| "udp://tracker.opentrackr.org:1337/announce"
           "udp://open.stealth.si:80/announce"
           "udp://tracker.openbittorrent.com:6969/announce"
           "udp://exodus.desync.com:6969/announce"
           "udp://tracker.torrent.eu.org:451/announce"
           "http://tracker.openbittorrent.com:80/announce" |]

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

    let private keyOf (url: string) =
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

    let sanitizeMagnet (link: MagnetLink) =
        // Known-good UDP trackers first so metadata announce does not wait on
        // the dead HTTP dump that many magnets still carry.
        MagnetLink(link.InfoHashes, link.Name, sanitize (Seq.append extra link.AnnounceUrls), link.Webseeds, link.Size)
