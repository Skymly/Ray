namespace Ray.Http

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open Ray.Core

type ProbeResult =
    { Uri: Uri
      FileName: string
      Total: int64 option
      AcceptRanges: bool }

module HttpProbe =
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

    let probe (http: HttpClient) (url: string) (ct: CancellationToken) = task {
        let tryOnce (withRange: bool) = task {
            use req = new HttpRequestMessage(HttpMethod.Get, url)

            if withRange then
                req.Headers.Range <- Headers.RangeHeaderValue(0L, 0L)

            let! resp = http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
            return resp
        }

        let! first = tryOnce true
        use resp =
            if
                first.StatusCode = HttpStatusCode.Forbidden
                || first.StatusCode = HttpStatusCode.MethodNotAllowed
                || int first.StatusCode = 416
            then
                first.Dispose()
                let fallback = (tryOnce false).GetAwaiter().GetResult()
                fallback
            else
                first

        if int resp.StatusCode >= 400 then
            failwith $"HTTP {int resp.StatusCode} {resp.ReasonPhrase}"

        let finalUri =
            match resp.RequestMessage with
            | null -> Uri url
            | msg when isNull msg.RequestUri -> Uri url
            | msg -> msg.RequestUri

        let contentRange = resp.Content.Headers.ContentRange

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

        // If the server ignored Range and sent 200 with a large body, ranges are not usable.
        let rangesOk =
            acceptRanges
            && resp.StatusCode = HttpStatusCode.PartialContent
            && total.IsSome

        return
            { Uri = finalUri
              FileName = fileNameFrom resp finalUri
              Total = total
              AcceptRanges = rangesOk }
    }

    let isTransient (ex: exn) =
        match ex with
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
