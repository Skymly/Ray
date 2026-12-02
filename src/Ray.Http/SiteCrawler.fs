namespace Ray.Http

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Text.RegularExpressions
open System.Threading
open AngleSharp.Dom
open AngleSharp.Html.Parser
open Ray.Core

type CrawlOptions =
    { StartUrl: string
      MaxDepth: int
      MaxItems: int
      SameSite: bool
      Extensions: string
      OfflineDirectory: string option }

type CrawlItem =
    { Url: string
      IsPage: bool
      Size: int64 option
      LocalPath: string option
      Error: string option }

type CrawlResult =
    { Items: CrawlItem list
      OfflineIndex: string option
      LimitReached: bool }

module SiteCrawler =
    let private canonical (uri: Uri) = UriBuilder(uri, Fragment = "").Uri
    let private cssReferences = Regex("""url\(\s*['"]?(?<url>[^'")]+)['"]?\s*\)|@import\s+['"](?<url>[^'"]+)['"]""", RegexOptions.IgnoreCase)

    let crawl (http: HttpClient) (options: CrawlOptions) (ct: CancellationToken) = task {
        let start =
            RequestContext.tryHttpUri options.StartUrl |> Option.map canonical
            |> Option.defaultWith (fun () -> invalidArg "StartUrl" "起始页必须是 HTTP(S) 地址")
        if options.MaxDepth < 0 || options.MaxDepth > 20 || options.MaxItems < 1 || options.MaxItems > 10000 then
            invalidArg "options" "抓取深度范围 0–20，数量上限范围 1–10000"
        let offline = options.OfflineDirectory |> Option.map Path.GetFullPath
        offline |> Option.iter (Directory.CreateDirectory >> ignore)
        let allowed (uri: Uri) = not options.SameSite || RequestContext.sameOrigin start uri
        let resolve (baseUri: Uri) (value: string) =
            match Uri.TryCreate(baseUri, value) with
            | true, uri -> RequestContext.tryHttpUri uri.AbsoluteUri |> Option.map canonical |> Option.filter allowed
            | _ -> None
        let pending = Queue<Uri * int * bool>()
        let seen = HashSet<string>(StringComparer.Ordinal)
        let paths = Dictionary<string, string>(StringComparer.Ordinal)
        let pages = ResizeArray<IDocument * Uri * string>()
        let styles = ResizeArray<string * Uri * string>()
        let results = ResizeArray<CrawlItem>()
        let mutable limited = false
        let enqueue (uri: Uri) depth resource =
            if not (seen.Contains uri.AbsoluteUri) && allowed uri then
                if seen.Count >= options.MaxItems then limited <- true
                else
                    seen.Add uri.AbsoluteUri |> ignore
                    pending.Enqueue(uri, depth, resource)
        let matches (uri: Uri) =
            String.IsNullOrWhiteSpace options.Extensions ||
            Classification.extensions options.Extensions |> Array.contains (Path.GetExtension(uri.AbsolutePath).ToLowerInvariant())
        let localName (uri: Uri) isPage mediaType =
            if uri = start then "index.html"
            else
                let extension =
                    if isPage then ".html"
                    elif mediaType = "text/css" then ".css"
                    else Path.GetExtension(uri.AbsolutePath) |> FileNames.sanitize |> fun value -> if value = "download" then ".bin" else value
                Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes uri.AbsoluteUri)).Substring(0, 20) + extension
        let attributes = [ "href"; "src"; "poster"; "data"; "srcset"; "style" ]
        let attributeUrls (attribute: string) (value: string) =
            if attribute = "srcset" then
                value.Split(',') |> Array.map (fun entry -> entry.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries) |> Array.tryHead |> Option.defaultValue "")
            elif attribute = "style" then
                cssReferences.Matches value |> Seq.map (fun m -> m.Groups["url"].Value.Trim()) |> Seq.toArray
            else [| value |]
        use transport = RequestTransport.Create(http, start.AbsoluteUri, RequestContext.empty)
        enqueue start 0 false
        while pending.Count > 0 do
            ct.ThrowIfCancellationRequested()
            let uri, depth, resource = pending.Dequeue()
            try
                let! response = transport.Get(uri, None, ct)
                use message = response.Response
                DownloadResponse.ensureSuccess message
                if not (allowed response.Uri) then
                    raise (RequestFailure("重定向超出同站范围", false))
                let mediaType =
                    if isNull message.Content.Headers.ContentType then "" else message.Content.Headers.ContentType.MediaType
                let isPage = mediaType = "text/html" || mediaType = "application/xhtml+xml"
                let size = if message.Content.Headers.ContentLength.HasValue then Some message.Content.Headers.ContentLength.Value else None
                let save = offline.IsSome && (isPage || resource || matches uri)
                let path = if save then Some(Path.Combine(offline.Value, localName uri isPage mediaType)) else None
                if isPage || mediaType = "text/css" then
                    use! stream = message.Content.ReadAsStreamAsync ct
                    use buffer = new MemoryStream()
                    let bytes = Array.zeroCreate<byte> 8192
                    let mutable reading = true
                    while reading do
                        let! count = stream.ReadAsync(bytes.AsMemory(), ct)
                        if count = 0 then reading <- false
                        else
                            if buffer.Length + int64 count > 8L * 1024L * 1024L then
                                raise (RequestFailure("页面或样式表超过 8 MiB 上限", false))
                            buffer.Write(bytes, 0, count)
                    let charset =
                        try
                            if isNull message.Content.Headers.ContentType || String.IsNullOrWhiteSpace message.Content.Headers.ContentType.CharSet then Encoding.UTF8
                            else Encoding.GetEncoding(message.Content.Headers.ContentType.CharSet.Trim('"'))
                        with _ -> Encoding.UTF8
                    let text = charset.GetString(buffer.ToArray())
                    if isPage then
                        let document = HtmlParser().ParseDocument text
                        let baseElement = document.QuerySelector "base[href]"
                        let baseUri =
                            if isNull baseElement then response.Uri
                            else resolve response.Uri (baseElement.GetAttribute "href") |> Option.defaultValue response.Uri
                        for element in document.QuerySelectorAll "[href],[src],[poster],[data],[srcset],[style]" do
                            for attribute in attributes do
                                if element.HasAttribute attribute then
                                    let isLink = element.LocalName = "a" && attribute = "href"
                                    let nextDepth = if isLink then depth + 1 else depth
                                    if (isLink && depth < options.MaxDepth) || (not isLink && offline.IsSome) then
                                        for value in attributeUrls attribute (element.GetAttribute attribute) do
                                            resolve baseUri value |> Option.iter (fun target -> enqueue target nextDepth (not isLink))
                        path |> Option.iter (fun path -> pages.Add(document, baseUri, path))
                    elif offline.IsSome then
                        for m in cssReferences.Matches text do
                            resolve response.Uri m.Groups["url"].Value |> Option.iter (fun target -> enqueue target depth true)
                        path |> Option.iter (fun path -> styles.Add(text, response.Uri, path))
                elif save then
                    use! stream = message.Content.ReadAsStreamAsync ct
                    use file = new FileStream(path.Value + ".part", FileMode.Create, FileAccess.Write, FileShare.None, 81920, true)
                    do! stream.CopyToAsync(file, ct)
                    do! file.FlushAsync ct
                    file.Close()
                    File.Move(path.Value + ".part", path.Value, true)
                path |> Option.iter (fun value ->
                    paths[uri.AbsoluteUri] <- value
                    paths[(canonical response.Uri).AbsoluteUri] <- value)
                if isPage || matches uri then
                    results.Add { Url = uri.AbsoluteUri; IsPage = isPage; Size = size; LocalPath = path; Error = None }
            with
            | :? OperationCanceledException -> ct.ThrowIfCancellationRequested()
            | ex ->
                let message = match ex with RequestFailure(message, _) -> message | _ -> "无法读取此链接"
                results.Add { Url = uri.AbsoluteUri; IsPage = false; Size = None; LocalPath = None; Error = Some message }
        let rewrite baseUri value =
            match resolve baseUri value with
            | Some uri ->
                match paths.TryGetValue uri.AbsoluteUri with
                | true, path -> Path.GetFileName path
                | _ -> uri.AbsoluteUri
            | None ->
                match Uri.TryCreate(baseUri, value) with true, uri -> uri.AbsoluteUri | _ -> value
        let rewriteCss baseUri text =
            cssReferences.Replace(text, MatchEvaluator(fun m ->
                let group = m.Groups["url"]
                let first = group.Index - m.Index
                m.Value.Substring(0, first) + rewrite baseUri group.Value + m.Value.Substring(first + group.Length)))
        for text, uri, path in styles do
            ct.ThrowIfCancellationRequested()
            do! File.WriteAllTextAsync(path, rewriteCss uri text, ct)
        for document, uri, path in pages do
            ct.ThrowIfCancellationRequested()
            for element in document.QuerySelectorAll "base" do element.Remove()
            for element in document.QuerySelectorAll "[href],[src],[poster],[data],[srcset],[style]" do
                for attribute in attributes do
                    if element.HasAttribute attribute then
                        let value = element.GetAttribute attribute
                        let rewritten =
                            if attribute = "style" then rewriteCss uri value
                            elif attribute = "srcset" then
                                value.Split(',') |> Array.map (fun entry ->
                                    let pieces = entry.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)
                                    if pieces.Length = 0 then "" else rewrite uri pieces[0] + (if pieces.Length > 1 then " " + pieces[1] else ""))
                                |> String.concat ", "
                            else rewrite uri value
                        element.SetAttribute(attribute, rewritten)
            do! File.WriteAllTextAsync(path, "<!DOCTYPE html>\n" + document.DocumentElement.OuterHtml, ct)
        return
            { Items = List.ofSeq results
              OfflineIndex = match paths.TryGetValue start.AbsoluteUri with true, path when File.Exists path -> Some path | _ -> None
              LimitReached = limited }
    }
