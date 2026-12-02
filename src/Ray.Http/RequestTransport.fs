namespace Ray.Http

open System
open System.Net
open System.Net.Http
open System.Net.Http.Headers
open System.Text
open System.Threading
open Ray.Core

type DownloadResponse =
    { Response: HttpResponseMessage
      Uri: Uri
      CanSendSensitive: bool }

module DownloadResponse =
    let ensureSuccess (response: HttpResponseMessage) =
        if not response.IsSuccessStatusCode then
            let code = int response.StatusCode
            raise (RequestFailure($"HTTP {code}", code >= 500 || code = 408 || code = 429))

type RequestTransport private (http: HttpClient, ownsClient: bool, origin: Uri, context: RequestContext) =
    let authorization =
        if context.Username = "" then
            context.Authorization
        else
            let value = Convert.ToBase64String(Encoding.UTF8.GetBytes(context.Username + ":" + context.Password))
            "Basic " + value

    let referer =
        RequestContext.tryHttpUri context.Referer
        |> Option.map (fun uri -> uri.GetLeftPart(UriPartial.Query))

    let addHeader (request: HttpRequestMessage) (name: string) (value: string) =
        if value <> "" then
            request.Headers.TryAddWithoutValidation(name, value) |> ignore

    static member CreateClient(?proxy: WebProxy) =
        let handler =
            new SocketsHttpHandler(
                AllowAutoRedirect = false,
                UseCookies = false,
                EnableMultipleHttp2Connections = true,
                PooledConnectionLifetime = TimeSpan.FromMinutes 5.0,
                PooledConnectionIdleTimeout = TimeSpan.FromMinutes 2.0,
                MaxConnectionsPerServer = 32,
                AutomaticDecompression = DecompressionMethods.None)

        proxy |> Option.iter (fun value -> handler.Proxy <- value)
        let http = new HttpClient(handler, true)
        http.Timeout <- Timeout.InfiniteTimeSpan
        http.DefaultRequestHeaders.UserAgent.ParseAdd "Ray/1.0"
        http

    static member Create(shared: HttpClient, url: string, context: RequestContext) =
        let origin =
            RequestContext.tryHttpUri url
            |> Option.defaultWith (fun () -> raise (RequestFailure("下载地址必须为 HTTP(S) URL，且不可包含用户名和密码", false)))

        let context =
            match RequestContext.validate context with
            | Ok value -> value
            | Error message -> raise (RequestFailure(message, false))

        let proxy =
            RequestContext.tryHttpUri context.ProxyUrl
            |> Option.map (fun address ->
                let proxy = WebProxy(address, false)

                if context.ProxyUsername <> "" then
                    proxy.Credentials <- NetworkCredential(context.ProxyUsername, context.ProxyPassword)

                proxy)

        // A caller-supplied client may have automatic redirects or a shared cookie jar.
        // Requests using browser headers, authentication or proxy settings own their handler.
        let privateClient = { context with HlsVariantUrl = "" } <> RequestContext.empty
        let http = if privateClient then RequestTransport.CreateClient(?proxy = proxy) else shared
        new RequestTransport(http, privateClient, origin, context)

    member _.Origin = origin

    member _.Get(uri: Uri, range: RangeHeaderValue option, ct: CancellationToken, ?allowSensitive: bool, ?ifRange: string) = task {
        let mutable target =
            RequestContext.tryHttpUri uri.OriginalString
            |> Option.defaultWith (fun () -> raise (RequestFailure("请求地址必须为 HTTP(S) URL，且不可包含用户名和密码", false)))

        let mutable canSendSensitive = defaultArg allowSensitive true && RequestContext.sameOrigin origin target
        let mutable remaining = 10
        let mutable received = None

        while received.IsNone do
            use message = new HttpRequestMessage(HttpMethod.Get, target)
            range |> Option.iter (fun value -> message.Headers.Range <- value)
            ifRange |> Option.iter (addHeader message "If-Range")
            addHeader message "Accept-Encoding" "identity"
            addHeader message "User-Agent" context.UserAgent

            if canSendSensitive then
                addHeader message "Cookie" context.Cookie
                addHeader message "Authorization" authorization

                match referer with
                | Some value when target.Scheme = Uri.UriSchemeHttps || not (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) ->
                    addHeader message "Referer" value
                | _ -> ()

            let! response = http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, ct)

            match int response.StatusCode with
            | 301 | 302 | 303 | 307 | 308 ->
                use redirect = response

                if remaining = 0 then
                    raise (RequestFailure("HTTP 重定向次数过多", false))

                let location = redirect.Headers.Location
                if isNull location then
                    raise (RequestFailure("HTTP 重定向缺少目标地址", false))

                let next =
                    match Uri.TryCreate(target, location) with
                    | true, resolved -> RequestContext.tryHttpUri resolved.AbsoluteUri
                    | _ -> None
                    |> Option.defaultWith (fun () -> raise (RequestFailure("HTTP 重定向目标无效", false)))

                canSendSensitive <- canSendSensitive && RequestContext.sameOrigin target next
                target <- next
                remaining <- remaining - 1
            | _ ->
                let effective =
                    match response.RequestMessage with
                    | null -> target
                    | sent when isNull sent.RequestUri -> target
                    | sent -> sent.RequestUri

                received <- Some
                    { Response = response
                      Uri = effective
                      CanSendSensitive = canSendSensitive && RequestContext.sameOrigin target effective }

        return received.Value
    }

    interface IDisposable with
        member _.Dispose() =
            if ownsClient then http.Dispose()
