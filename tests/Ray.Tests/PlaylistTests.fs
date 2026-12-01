module Ray.Tests.PlaylistTests

open System
open Xunit
open Ray.Hls

let baseUri = Uri "https://cdn.example.com/vod/index.m3u8"

[<Fact>]
let ``parse master playlist and pick variants`` () =
    let text =
        """#EXTM3U
#EXT-X-STREAM-INF:BANDWIDTH=1280000,RESOLUTION=1280x720
720.m3u8
#EXT-X-STREAM-INF:BANDWIDTH=2560000,RESOLUTION=1920x1080
1080.m3u8
"""

    match Playlist.parse text baseUri with
    | Error e -> failwith e
    | Ok(Master variants) ->
        Assert.Equal(2, variants.Length)
        Assert.Equal(2560000, variants[1].Bandwidth)
        Assert.Equal(Uri "https://cdn.example.com/vod/1080.m3u8", variants[1].Uri)
        Assert.Equal(Some(1920, 1080), variants[1].Resolution)
    | Ok _ -> failwith "expected master"

[<Fact>]
let ``parse media playlist with key and endlist`` () =
    let text =
        """#EXTM3U
#EXT-X-VERSION:3
#EXT-X-TARGETDURATION:10
#EXT-X-MEDIA-SEQUENCE:5
#EXT-X-KEY:METHOD=AES-128,URI="key.bin",IV=0x00000000000000000000000000000005
#EXTINF:9.0,
seg0.ts
#EXTINF:9.0,
https://cdn.example.com/other/seg1.ts
#EXT-X-ENDLIST
"""

    match Playlist.parse text baseUri with
    | Error e -> failwith e
    | Ok(Media m) ->
        Assert.True m.Ended
        Assert.Equal(2, m.Segments.Length)
        Assert.Equal(Uri "https://cdn.example.com/vod/seg0.ts", m.Segments[0].Uri)
        Assert.Equal(5L, m.Segments[0].Sequence)
        Assert.Equal(6L, m.Segments[1].Sequence)

        match m.Segments[0].Encryption with
        | Aes128(uri, iv) ->
            Assert.Equal("https://cdn.example.com/vod/key.bin", uri)
            Assert.True iv.IsSome
        | _ -> failwith "expected aes"
    | Ok _ -> failwith "expected media"

[<Fact>]
let ``reject missing header`` () =
    match Playlist.parse "not a playlist" baseUri with
    | Error _ -> ()
    | Ok _ -> failwith "should fail"

[<Fact>]
let ``detect live by missing endlist`` () =
    let text =
        """#EXTM3U
#EXTINF:4.0,
a.ts
"""

    match Playlist.parse text baseUri with
    | Ok(Media m) -> Assert.False m.Ended
    | other -> failwith $"unexpected {other}"

[<Theory>]
[<InlineData("#EXT-X-SESSION-KEY:METHOD=SAMPLE-AES,KEYFORMAT=\"com.apple.streamingkeydelivery\",URI=\"skd://key\"")>]
[<InlineData("#EXT-X-KEY:METHOD=AES-128,KEYFORMAT=\"com.example.drm\",URI=\"key.bin\"")>]
let ``reject unsupported HLS encryption at either manifest level`` keyTag =
    let text = $"#EXTM3U\n{keyTag}\n#EXTINF:4,\nsegment.ts\n#EXT-X-ENDLIST"
    match Playlist.parse text baseUri with
    | Error _ -> ()
    | Ok _ -> failwith "unsupported encryption was accepted"
