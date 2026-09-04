module Ray.Tests.HttpTests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Xunit
open Ray.Core
open Ray.Engine
open Ray.Http

type RangeServer(data: byte[]) =
    let listener = new TcpListener(IPAddress.Loopback, 0)
    let cts = new CancellationTokenSource()
    let mutable worker = Task.CompletedTask

    let rec readHeaders (reader: StreamReader) (acc: string list) =
        let line = reader.ReadLine()

        if isNull line || line.Length = 0 then
            List.rev acc
        else
            readHeaders reader (line :: acc)

    let handle (client: Sockets.TcpClient) =
        use client = client
        use stream = client.GetStream()
        use reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true)
        let headers = readHeaders reader []

        match headers with
        | request :: _ ->
            let range =
                headers
                |> List.tryFind (fun h -> h.StartsWith("Range:", StringComparison.OrdinalIgnoreCase))
                |> Option.map (fun h -> h.Substring("Range:".Length).Trim())

            let write (status: string) (extra: string) (slice: byte[]) (offset: int) (count: int) =
                let head =
                    $"HTTP/1.1 {status}\r\nContent-Length: {count}\r\nAccept-Ranges: bytes\r\n{extra}Connection: close\r\n\r\n"

                let hb = Encoding.ASCII.GetBytes head
                stream.Write(hb, 0, hb.Length)
                stream.Write(slice, offset, count)
                stream.Flush()

            match range with
            | Some r when r.StartsWith("bytes=") ->
                let spec = r.Substring("bytes=".Length)
                let parts = spec.Split('-')
                let start = int parts[0]
                let finish = if parts.Length > 1 && parts[1] <> "" then int parts[1] else data.Length - 1
                let count = finish - start + 1
                let extra = $"Content-Range: bytes {start}-{finish}/{data.Length}\r\n"
                write "206 Partial Content" extra data start count
            | _ -> write "200 OK" $"Content-Disposition: attachment; filename=\"blob.bin\"\r\n" data 0 data.Length
        | [] -> ()

    member _.Start() =
        listener.Start()
        worker <-
            task {
                while not cts.IsCancellationRequested do
                    try
                        let! client = listener.AcceptTcpClientAsync cts.Token
                        Task.Run(fun () -> handle client) |> ignore
                    with
                    | :? OperationCanceledException -> ()
                    | _ -> ()
            }

        let ep = listener.LocalEndpoint :?> IPEndPoint
        $"http://127.0.0.1:{ep.Port}/file.bin"

    member _.Dispose() =
        cts.Cancel()
        listener.Stop()
        cts.Dispose()

    interface IDisposable with
        member this.Dispose() = this.Dispose()

[<Fact>]
let ``range download matches source hash`` () =
    let payload = Array.init 200_000 (fun i -> byte (i % 251))
    use server = new RangeServer(payload)
    let url = server.Start()
    let tmp = Path.Combine(Path.GetTempPath(), "ray-tests", Guid.NewGuid().ToString("N"))
    Directory.CreateDirectory tmp |> ignore
    let db = Path.Combine(tmp, "ray.db")
    let destDir = Path.Combine(tmp, "dl")
    Directory.CreateDirectory destDir |> ignore

    use http = new HttpClient()
    http.Timeout <- Timeout.InfiniteTimeSpan
    use store = new TaskStore(db)

    let settings =
        { EngineSettings.defaults with
            SaveDirectory = destDir
            ConnectionsPerTask = 4
            ChunkSizeBytes = 16 * 1024
            MaxRetries = 2 }

    use manager = new DownloadManager(settings, store, http)
    manager.Register(Http, HttpDownload.start)

    let info = manager.Add(url, destDir)
    let sw = Diagnostics.Stopwatch.StartNew()

    let rec wait () =
        if sw.Elapsed > TimeSpan.FromSeconds 15.0 then
            failwith "timeout"
        else
            match manager.Snapshot() |> List.tryFind (fun t -> t.Id = info.Id) with
            | Some t when t.State = Completed -> t
            | Some t when t.State = Failed -> failwith (defaultArg t.Error "failed")
            | _ ->
                Thread.Sleep 50
                wait ()

    let doneInfo = wait ()
    let bytes = File.ReadAllBytes doneInfo.SavePath
    Assert.Equal(payload.Length, bytes.Length)
    Assert.Equal<byte>(SHA256.HashData payload, SHA256.HashData bytes)
