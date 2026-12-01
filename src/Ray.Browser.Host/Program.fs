namespace Ray.Browser.Host

open System
open System.Threading
open Ray.Core
open Ray.Browser

module Program =
    let private run directory origin =
        task {
            use input = Console.OpenStandardInput()
            use output = Console.OpenStandardOutput()
            use timeout = new CancellationTokenSource(TimeSpan.FromSeconds 28.0)

            let! reply =
                task {
                    try
                        match Bridge.readConfiguration directory with
                        | Some(origins, key) when Bridge.originAllowed origins origin ->
                            let! request = Bridge.readFrame<BrowserRequest> input timeout.Token
                            return! Bridge.send (Bridge.pipeName directory) key origin request timeout.Token
                        | _ ->
                            return Bridge.failure "此扩展未获 Ray 授权，请检查本机桥接配置。"
                    with _ ->
                        return Bridge.failure "无法读取浏览器消息。"
                }

            do! Bridge.writeFrame output reply CancellationToken.None
        }

    [<EntryPoint>]
    let main args =
        let directory = EngineSettings.appDataDirectory ()
        match args with
        | [||] -> 1
        | _ when args[0] = "--configure" ->
            try
                Bridge.configure directory args[1..]
                0
            with _ ->
                Console.Error.WriteLine("Ray could not save the bridge configuration. Check the extension IDs and Windows account.")
                1
        | _ ->
            try
                (run directory args[0]).GetAwaiter().GetResult()
                0
            with _ ->
                1
