namespace Ray.Torrent

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Threading
open System.Threading.Tasks

module TrackerList =
    /// ngosang/trackerslist is the de-facto maintained public tracker list.
    /// trackers_best.txt is curated and short (~20 entries), ideal for a
    /// single small request.
    let private sourceUrl =
        "https://raw.githubusercontent.com/ngosang/trackerslist/master/trackers_best.txt"

    let private cacheFile (cacheDir: string) =
        Path.Combine(cacheDir, "trackers.txt")

    /// Refresh interval for the cached tracker list. Cold swarms change little
    /// over a day, so a 24h TTL keeps us current without hammering GitHub.
    let private ttl = TimeSpan.FromHours 24.0

    let parse (text: string) =
        let seen = HashSet<string>(StringComparer.Ordinal)

        [| for line in text.Split('\n') do
               let url = line.Trim()

               if
                   url.Length > 0
                   && not (url.StartsWith("#", StringComparison.Ordinal))
               then
                   // Reuse Trackers.keyOf so dead hosts, bad schemes and
                   // duplicates are filtered the same way as sanitize.
                   match Trackers.keyOf url with
                   | Some _ when seen.Add url -> url
                   | _ -> () |]

    let private readCache (path: string) =
        try
            if File.Exists path then
                Some(File.ReadAllText path)
            else
                None
        with _ ->
            None

    let private writeCache (path: string) (text: string) =
        try
            let dir = Path.GetDirectoryName path

            if not (String.IsNullOrEmpty dir) then
                Directory.CreateDirectory dir |> ignore

            File.WriteAllText(path, text)
        with _ ->
            ()

    let private isFresh (path: string) =
        try
            File.Exists path
            && (DateTime.UtcNow - File.GetLastWriteTimeUtc path) < ttl
        with _ ->
            false

    let private fetch (http: HttpClient) (ct: CancellationToken) =
        task {
            try
                use linked = CancellationTokenSource.CreateLinkedTokenSource ct
                linked.CancelAfter(TimeSpan.FromSeconds 8.0)
                use req = new HttpRequestMessage(HttpMethod.Get, sourceUrl)

                req.Headers.TryAddWithoutValidation(
                    "User-Agent",
                    "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36"
                )
                |> ignore

                use! resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token)

                if not resp.IsSuccessStatusCode then
                    return None
                else
                    let! text = resp.Content.ReadAsStringAsync linked.Token
                    return Some text
            with _ ->
                return None
        }

    /// Returns the freshest tracker list available. Hits the cache when fresh,
    /// otherwise fetches from GitHub, writes the cache, and returns the parsed
    /// list. On fetch failure falls back to the stale cache (better than
    /// nothing for a cold swarm). Never throws.
    let tryLoad (http: HttpClient) (cacheDir: string) (ct: CancellationToken) : Task<string[]> =
        task {
            let path = cacheFile cacheDir

            if isFresh path then
                match readCache path with
                | Some text -> return parse text
                | None -> return [||]
            else
                let! fetched = fetch http ct

                match fetched with
                | Some text ->
                    writeCache path text
                    return parse text
                | None ->
                    // Offline or GitHub unreachable: stale cache still helps.
                    match readCache path with
                    | Some text -> return parse text
                    | None -> return [||]
        }

    /// Synchronous read of the cached list without any network access. Used
    /// by addTrackers which runs synchronously inside the session loop.
    let cached (cacheDir: string) =
        match readCache (cacheFile cacheDir) with
        | Some text -> parse text
        | None -> [||]
