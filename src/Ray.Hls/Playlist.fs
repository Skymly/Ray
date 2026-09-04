namespace Ray.Hls

open System
open System.Globalization

type Encryption =
    | Unencrypted
    | Aes128 of uri: string * iv: byte[] option

type Segment =
    { Uri: Uri
      Duration: float
      Encryption: Encryption
      Sequence: int64 }

type Variant =
    { Uri: Uri
      Bandwidth: int
      Resolution: (int * int) option }

type PlaylistKind =
    | Master of Variant list
    | Media of
        {| MediaSequence: int64
           MapUri: Uri option
           Segments: Segment list
           Ended: bool |}

module Playlist =
    let private splitAttrs (s: string) =
        let rec loop (input: string) acc =
            let trimmed = input.TrimStart()

            if trimmed.Length = 0 then
                List.rev acc
            else
                let eq = trimmed.IndexOf '='

                if eq < 0 then
                    List.rev ((trimmed, "") :: acc)
                else
                    let key = trimmed.Substring(0, eq)
                    let rest = trimmed.Substring(eq + 1)

                    if rest.StartsWith("\"") then
                        let close = rest.IndexOf('"', 1)
                        let value = if close < 0 then rest.Substring 1 else rest.Substring(1, close - 1)
                        let after = if close < 0 then "" else rest.Substring(close + 1).TrimStart ','
                        loop after ((key, value) :: acc)
                    else
                        let comma = rest.IndexOf ','
                        let value = if comma < 0 then rest else rest.Substring(0, comma)
                        let after = if comma < 0 then "" else rest.Substring(comma + 1)
                        loop after ((key, value) :: acc)

        loop s [] |> Map.ofList

    let private parseIv (raw: string) =
        let hex =
            if raw.StartsWith("0x", StringComparison.OrdinalIgnoreCase) then
                raw.Substring 2
            else
                raw

        if hex.Length % 2 <> 0 then
            None
        else
            try
                Some(Convert.FromHexString hex)
            with _ ->
                None

    let private resolve (baseUri: Uri) (ref: string) = Uri(baseUri, ref.Trim())

    let parse (text: string) (baseUri: Uri) : Result<PlaylistKind, string> =
        let lines =
            text.Replace("\r\n", "\n").Split('\n')
            |> Array.map (fun l -> l.Trim())
            |> Array.filter (fun l -> l.Length > 0)

        if lines.Length = 0 || not (lines[0].StartsWith("#EXTM3U", StringComparison.Ordinal)) then
            Error "不是有效的 HLS 播放列表"
        else
            let mutable i = 1
            let mutable seq = 0L
            let mutable ended = false
            let mutable currentEnc = Unencrypted
            let mutable pendingDuration = None
            let mutable mapUri = None
            let variants = ResizeArray<Variant>()
            let segments = ResizeArray<Segment>()
            let mutable pendingStream = None
            let mutable error = None

            while i < lines.Length && error.IsNone do
                let line = lines[i]

                if line.StartsWith("#EXT-X-STREAM-INF:", StringComparison.Ordinal) then
                    pendingStream <- Some(splitAttrs (line.Substring("#EXT-X-STREAM-INF:".Length)))
                elif line.StartsWith("#EXT-X-MEDIA-SEQUENCE:", StringComparison.Ordinal) then
                    match Int64.TryParse(line.Substring("#EXT-X-MEDIA-SEQUENCE:".Length)) with
                    | true, n -> seq <- n
                    | _ -> ()
                elif line.StartsWith("#EXT-X-MAP:", StringComparison.Ordinal) then
                    let attrs = splitAttrs (line.Substring("#EXT-X-MAP:".Length))

                    match attrs.TryFind "URI" with
                    | Some uri -> mapUri <- Some(resolve baseUri uri)
                    | None -> ()
                elif line.StartsWith("#EXT-X-KEY:", StringComparison.Ordinal) then
                    let attrs = splitAttrs (line.Substring("#EXT-X-KEY:".Length))

                    match attrs.TryFind "METHOD" with
                    | Some "NONE" -> currentEnc <- Unencrypted
                    | Some "AES-128" ->
                        match attrs.TryFind "URI" with
                        | Some uri ->
                            let iv = attrs.TryFind "IV" |> Option.bind parseIv
                            currentEnc <- Aes128(string (resolve baseUri uri), iv)
                        | None -> error <- Some "AES-128 缺少 URI"
                    | Some other -> error <- Some $"不支持的加密方法: {other}"
                    | None -> error <- Some "KEY 缺少 METHOD"
                elif line.StartsWith("#EXTINF:", StringComparison.Ordinal) then
                    let payload = line.Substring("#EXTINF:".Length)
                    let comma = payload.IndexOf ','
                    let num = if comma < 0 then payload else payload.Substring(0, comma)

                    match Double.TryParse(num, NumberStyles.Float, CultureInfo.InvariantCulture) with
                    | true, d -> pendingDuration <- Some d
                    | _ -> pendingDuration <- Some 0.0
                elif line.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal) then
                    ended <- true
                elif line.StartsWith("#") then
                    ()
                else
                    match pendingStream with
                    | Some attrs ->
                        let bw =
                            attrs.TryFind "BANDWIDTH"
                            |> Option.bind (fun s ->
                                match Int32.TryParse s with
                                | true, n -> Some n
                                | _ -> None)
                            |> Option.defaultValue 0

                        let res =
                            attrs.TryFind "RESOLUTION"
                            |> Option.bind (fun s ->
                                let parts = s.Split 'x'

                                if parts.Length = 2 then
                                    match Int32.TryParse parts[0], Int32.TryParse parts[1] with
                                    | (true, w), (true, h) -> Some(w, h)
                                    | _ -> None
                                else
                                    None)

                        variants.Add
                            { Uri = resolve baseUri line
                              Bandwidth = bw
                              Resolution = res }

                        pendingStream <- None
                    | None ->
                        match pendingDuration with
                        | Some duration ->
                            segments.Add
                                { Uri = resolve baseUri line
                                  Duration = duration
                                  Encryption = currentEnc
                                  Sequence = seq }

                            seq <- seq + 1L
                            pendingDuration <- None
                        | None ->
                            segments.Add
                                { Uri = resolve baseUri line
                                  Duration = 0.0
                                  Encryption = currentEnc
                                  Sequence = seq }

                            seq <- seq + 1L

                i <- i + 1

            match error with
            | Some e -> Error e
            | None when variants.Count > 0 -> Ok(Master(List.ofSeq variants))
            | None when segments.Count > 0 ->
                Ok(
                    Media
                        {| MediaSequence = 0L
                           MapUri = mapUri
                           Segments = List.ofSeq segments
                           Ended = ended |}
                )
            | None -> Error "播放列表为空"
