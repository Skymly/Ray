namespace Ray.Http

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Ray.Core

type ProbeResult =
    { Uri: Uri
      CanSendSensitive: bool
      FileName: string
      Total: int64 option
      AcceptRanges: bool
      Validator: string option }

module HttpProbe =
    // RFC 9110: weak tags cannot be used for If-Range. A modification date is
    // strong enough only when it precedes the response Date by at least 60 s.
    let validator (resp: HttpResponseMessage) =
        let tag = resp.Headers.ETag
        if not (isNull tag) && not tag.IsWeak then Some(tag.ToString())
        elif resp.Content.Headers.LastModified.HasValue && resp.Headers.Date.HasValue
             && resp.Headers.Date.Value - resp.Content.Headers.LastModified.Value >= TimeSpan.FromSeconds 60. then
            Some(resp.Content.Headers.LastModified.Value.ToUniversalTime().ToString("R"))
        else None

    let private fileNameFrom (resp: HttpResponseMessage) (uri: Uri) =
        let fromHeader =
            let cd = resp.Content.Headers.ContentDisposition

            if isNull cd then
                None
            else
                let star =
                    if String.IsNullOrWhiteSpace cd.FileNameStar then None else Some cd.FileNameStar

                let plain =
                    if String.IsNullOrWhiteSpace cd.FileName then None else Some cd.FileName

                star
                |> Option.orElse plain
                |> Option.map (fun s -> s.Trim().Trim('"'))

        match fromHeader with
        | Some name -> FileNames.sanitize name
        | None -> FileNames.fromUrl (string uri)

    let probeWith (transport: RequestTransport) (ct: CancellationToken) = task {
        let! first = transport.Get(transport.Origin, Some(Headers.RangeHeaderValue(0L, 0L)), ct)

        let! chosen =
            if
                first.Response.StatusCode = HttpStatusCode.Forbidden
                || first.Response.StatusCode = HttpStatusCode.MethodNotAllowed
                || int first.Response.StatusCode = 416
            then
                first.Response.Dispose()
                transport.Get(transport.Origin, None, ct)
            else
                Task.FromResult first

        use resp = chosen.Response
        DownloadResponse.ensureSuccess resp

        let contentRange = resp.Content.Headers.ContentRange
        if resp.Content.Headers.ContentEncoding.Count > 0 then
            raise (RequestFailure("服务器未返回 identity 编码，无法保证下载字节一致性", false))
        if resp.StatusCode = HttpStatusCode.PartialContent &&
           (isNull contentRange || contentRange.Unit <> "bytes" || not contentRange.HasRange
            || not contentRange.HasLength || contentRange.From.Value <> 0L
            || contentRange.To.Value <> 0L || contentRange.Length.Value < 1L) then
            raise (RequestFailure("服务器返回无效的 Content-Range", false))

        let totalFromRange =
            if isNull contentRange || not contentRange.HasLength then
                None
            else
                Some contentRange.Length.Value

        let totalFromLength =
            if resp.Content.Headers.ContentLength.HasValue then
                Some resp.Content.Headers.ContentLength.Value
            else
                None

        let acceptRanges =
            resp.StatusCode = HttpStatusCode.PartialContent
            || resp.Headers.AcceptRanges |> Seq.exists (fun s -> s = "bytes")

        let total =
            match totalFromRange, resp.StatusCode, totalFromLength with
            | Some n, _, _ -> Some n
            | None, HttpStatusCode.OK, Some n when not acceptRanges || n > 1L -> Some n
            | None, _, Some n when n > 1L && resp.StatusCode <> HttpStatusCode.PartialContent -> Some n
            | _ -> None

        let rangesOk =
            acceptRanges
            && resp.StatusCode = HttpStatusCode.PartialContent
            && total.IsSome

        return
            { Uri = chosen.Uri
              CanSendSensitive = chosen.CanSendSensitive
              FileName = fileNameFrom resp chosen.Uri
              Total = total
              AcceptRanges = rangesOk
              Validator = validator resp }
    }

    let probe (http: HttpClient) (url: string) (ct: CancellationToken) = task {
        use transport = RequestTransport.Create(http, url, RequestContext.empty)
        return! probeWith transport ct
    }

    let isTransient (ex: exn) =
        match ex with
        | RequestFailure(_, retryable) -> retryable
        | :? OperationCanceledException -> false
        | :? HttpRequestException as h ->
            if h.StatusCode.HasValue then
                let code = int h.StatusCode.Value
                code >= 500 || code = 408 || code = 429
            else
                true
        | :? IO.IOException -> true
        | _ -> true

    let retry (attempts: int) (fn: CancellationToken -> Task<'T>) (ct: CancellationToken) = task {
        let mutable n = attempts
        let mutable delay = 300
        let mutable result = Unchecked.defaultof<'T>
        let mutable done' = false

        while not done' do
            try
                let! value = fn ct
                result <- value
                done' <- true
            with ex when n > 0 && isTransient ex && not ct.IsCancellationRequested ->
                n <- n - 1
                do! Task.Delay(millisecondsDelay = delay, cancellationToken = ct)
                delay <- min (delay * 2) 8000

        return result
    }
