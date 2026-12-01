namespace Ray.App

open System
open System.Net.Http
open System.Threading
open Ray.Browser
open Ray.Core
open Ray.Engine
open Ray.Hls

module BrowserInbox =
    let start appData (manager: DownloadManager) (http: HttpClient) (ct: CancellationToken) =
        let handle (request: BrowserRequest) cancellation =
            task {
                match request.Action with
                | "ping" -> return Bridge.accepted
                | "add"
                | "inspectHls" ->
                    match Bridge.parseSource request with
                    | Error message -> return Bridge.failure message
                    | Ok(url, protocol, fileName, context) ->
                        try
                            if request.Action = "inspectHls" then
                                let! target, playlist = HlsDownload.inspect http url context cancellation
                                return { Bridge.accepted with Url = target.AbsoluteUri; Text = playlist }
                            else
                                cancellation.ThrowIfCancellationRequested()
                                manager.Add(url, manager.Settings.SaveDirectory, ?fileName = fileName, requestContext = context, protocol = protocol)
                                |> ignore
                                return Bridge.accepted
                        with
                        | RequestFailure(message, _) -> return Bridge.failure message
                        | :? OperationCanceledException -> return Bridge.failure "Ray 浏览器请求超时。"
                        | _ -> return Bridge.failure "Ray 未能处理此链接，请在桌面应用中检查设置后重试。"
                | _ -> return Bridge.failure "Ray 浏览器请求类型无效。"
            }

        Bridge.listen (Bridge.pipeName appData) (fun () -> Bridge.readConfiguration appData) handle ct
