namespace Ray.Core

open System

exception RequestFailure of message: string * retryable: bool

[<CLIMutable; StructuredFormatDisplay("{Display}")>]
type RequestContext =
    { Cookie: string
      Referer: string
      UserAgent: string
      Authorization: string
      Username: string
      Password: string
      ProxyUrl: string
      ProxyUsername: string
      ProxyPassword: string
      HlsVariantUrl: string }

    member private _.Display = "RequestContext"
    override this.ToString() = this.Display

module RequestContext =
    let empty =
        { Cookie = ""
          Referer = ""
          UserAgent = ""
          Authorization = ""
          Username = ""
          Password = ""
          ProxyUrl = ""
          ProxyUsername = ""
          ProxyPassword = ""
          HlsVariantUrl = "" }

    let tryHttpUri (value: string) =
        match Uri.TryCreate(value, UriKind.Absolute) with
        | true, uri when
            (uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps)
            && uri.Host.Length > 0 && uri.UserInfo.Length = 0 -> Some uri
        | _ -> None

    let sameOrigin (left: Uri) (right: Uri) =
        left.Scheme = right.Scheme
        && String.Equals(left.IdnHost, right.IdnHost, StringComparison.OrdinalIgnoreCase)
        && left.Port = right.Port

    let validate (context: RequestContext) =
        let normalize = Option.ofObj >> Option.defaultValue ""

        let context =
            if isNull (box context) then empty
            else
                { Cookie = normalize context.Cookie
                  Referer = (normalize context.Referer).Trim()
                  UserAgent = normalize context.UserAgent
                  Authorization = normalize context.Authorization
                  Username = normalize context.Username
                  Password = normalize context.Password
                  ProxyUrl = (normalize context.ProxyUrl).Trim()
                  ProxyUsername = normalize context.ProxyUsername
                  ProxyPassword = normalize context.ProxyPassword
                  HlsVariantUrl = (normalize context.HlsVariantUrl).Trim() }

        let fields =
            [ context.Cookie, 32768
              context.Referer, 8192
              context.UserAgent, 2048
              context.Authorization, 16384
              context.Username, 1024
              context.Password, 4096
              context.ProxyUrl, 2048
              context.ProxyUsername, 1024
              context.ProxyPassword, 4096
              context.HlsVariantUrl, 8192 ]

        let invalidProxy =
            context.ProxyUrl <> ""
            && (tryHttpUri context.ProxyUrl
                |> Option.exists (fun proxy -> proxy.AbsolutePath = "/" && proxy.Query = "" && proxy.Fragment = "")
                |> not)

        if fields |> List.exists (fun (value, limit) -> value.Length > limit || Seq.exists Char.IsControl value) then
            Error "请求参数过长或包含控制字符"
        elif context.Referer <> "" && (tryHttpUri context.Referer).IsNone then
            Error "Referer 必须为 HTTP(S) URL"
        elif context.HlsVariantUrl <> "" && (tryHttpUri context.HlsVariantUrl).IsNone then
            Error "HLS 清晰度地址必须为 HTTP(S) URL"
        elif invalidProxy then
            Error "代理地址必须为 HTTP(S) 服务器地址，可包含端口"
        elif context.Username.Contains ':' then
            Error "Basic 认证用户名不能包含冒号"
        elif context.Authorization <> "" && (context.Username <> "" || context.Password <> "") then
            Error "请选择 Authorization 请求头或 Basic 用户名和密码其中一种"
        elif context.Password <> "" && context.Username = "" then
            Error "Basic 认证需要用户名"
        elif context.ProxyUrl = "" && (context.ProxyUsername <> "" || context.ProxyPassword <> "") then
            Error "代理认证需要代理地址"
        elif context.ProxyPassword <> "" && context.ProxyUsername = "" then
            Error "代理认证需要用户名"
        else
            Ok context
