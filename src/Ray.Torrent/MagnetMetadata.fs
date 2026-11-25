namespace Ray.Torrent

open System
open System.Collections.Generic
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open MonoTorrent

module MagnetMetadata =
    let maxBytes = 8 * 1024 * 1024
    let perRequestTimeout = TimeSpan.FromSeconds 4.0

    let v1Hex (link: MagnetLink) =
        let v1 = link.InfoHashes.V1

        if isNull (box v1) then
            None
        else
            Some(v1.ToHex().ToUpperInvariant())

    let cacheUrls (hex: string) =
        // Multiple mirrors: tryFetchWith races them and takes the first hit.
        // Cold swarms often have metadata cached on only one of these.
        [| $"https://itorrents.org/torrent/{hex}.torrent"
           $"https://torrent.itorrents.org/torrent/{hex}.torrent"
           $"https://torrage.info/torrent.php?h={hex}"
           $"http://torcache.site/torrent/{hex}.torrent"
           $"https://watercache.nanobytes.org/get/{hex}" |]

    let tryLoad (expected: InfoHashes) (bytes: byte[]) =
        if isNull bytes || bytes.Length < 16 || bytes.Length > maxBytes then
            None
        elif bytes[0] <> byte 'd' then
            None
        else
            try
                let torrent = Torrent.Load(ReadOnlySpan<byte> bytes)

                if torrent.InfoHashes.V1OrV2 = expected.V1OrV2 then
                    Some torrent
                else
                    None
            with _ ->
                None

    let private fetchOne (http: HttpClient) (url: string) (expected: InfoHashes) (ct: CancellationToken) = task {
        try
            use linked = CancellationTokenSource.CreateLinkedTokenSource ct
            linked.CancelAfter perRequestTimeout
            use req = new HttpRequestMessage(HttpMethod.Get, url)

            req.Headers.TryAddWithoutValidation(
                "User-Agent",
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36"
            )
            |> ignore

            req.Headers.TryAddWithoutValidation("Accept", "application/x-bittorrent,*/*")
            |> ignore

            use! resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, linked.Token)

            if not resp.IsSuccessStatusCode then
                return None
            else
                let len = resp.Content.Headers.ContentLength

                if len.HasValue && (len.Value <= 0L || len.Value > int64 maxBytes) then
                    return None
                else
                    let! bytes = resp.Content.ReadAsByteArrayAsync linked.Token
                    return tryLoad expected bytes
        with _ ->
            return None
    }

    let private cacheHttp =
        let handler =
            new SocketsHttpHandler(
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds 3.0,
                PooledConnectionLifetime = TimeSpan.FromMinutes 5.0
            )

        let client = new HttpClient(handler, true)
        client.Timeout <- TimeSpan.FromSeconds 8.0
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent",
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/122.0.0.0 Safari/537.36"
        )
        |> ignore

        client

    let tryFetchWith (http: HttpClient) (link: MagnetLink) (ct: CancellationToken) : Task<Torrent option> = task {
        match v1Hex link with
        | None -> return None
        | Some hex ->
            let pending = List<Task<Torrent option>>()

            for url in cacheUrls hex do
                pending.Add(fetchOne http url link.InfoHashes ct)

            let mutable found = None

            while found.IsNone && pending.Count > 0 && not ct.IsCancellationRequested do
                let! finished = Task.WhenAny(pending.ToArray())
                pending.Remove finished |> ignore

                if finished.Status = TaskStatus.RanToCompletion then
                    found <- finished.Result

            return found
    }

    let tryFetch (link: MagnetLink) (ct: CancellationToken) = tryFetchWith cacheHttp link ct
