module Ray.Tests.CoreTests

open System.IO
open Xunit
open Ray.Core

[<Fact>]
let ``sanitize drops path traversal`` () =
    Assert.Equal("secret.txt", FileNames.sanitize "..\\..\\secret.txt")
    Assert.Equal("passwd", FileNames.sanitize "/etc/passwd")

[<Fact>]
let ``sanitize blocks reserved windows names`` () =
    Assert.Equal("_CON.txt", FileNames.sanitize "CON.txt")

[<Fact>]
let ``fromUrl uses last path segment`` () =
    Assert.Equal("file.zip", FileNames.fromUrl "https://cdn.example.com/a/b/file.zip?token=1")
    Assert.Equal("magnet-download", FileNames.fromUrl "magnet:?xt=urn:btih:abc")
    Assert.Equal("[FHD]KAWD-795", FileNames.fromUrl "magnet:?xt=urn:btih:abc&dn=%5BFHD%5DKAWD-795&xl=5309311682")

[<Fact>]
let ``magnetSize reads xl`` () =
    Assert.Equal(Some 5309311682L, FileNames.magnetSize "magnet:?xt=urn:btih:abc&dn=x&xl=5309311682")
    Assert.True(FileNames.magnetSize("magnet:?xt=urn:btih:abc").IsNone)

[<Fact>]
let ``protocol detect`` () =
    Assert.Equal(Torrent, ProtocolDetect.fromUrl "magnet:?xt=urn:btih:abc")
    Assert.Equal(Torrent, ProtocolDetect.fromUrl "https://x.test/a.torrent")
    Assert.Equal(Hls, ProtocolDetect.fromUrl "https://x.test/vod/index.m3u8")
    Assert.Equal(Http, ProtocolDetect.fromUrl "https://x.test/file.bin")

[<Fact>]
let ``chunk split covers the whole file`` () =
    let chunks = Chunks.split 10L 4
    Assert.Equal(3, chunks.Length)
    Assert.Equal(0L, chunks[0].Offset)
    Assert.Equal(4L, chunks[0].Length)
    Assert.Equal(4L, chunks[1].Offset)
    Assert.Equal(4L, chunks[1].Length)
    Assert.Equal(8L, chunks[2].Offset)
    Assert.Equal(2L, chunks[2].Length)
    Assert.Equal(10L, chunks |> List.sumBy (fun c -> c.Length))

[<Fact>]
let ``chunk split empty`` () =
    Assert.True((Chunks.split 0L 4).IsEmpty)

[<Fact>]
let ``links parse keeps downloadable lines`` () =
    let urls =
        Links.parse (
            "https://cdn.example.com/a.bin\n"
            + "magnet:?xt=urn:btih:abc\n"
            + "hello world\n"
            + "https://x.test/video.m3u8"
        )

    Assert.Equal(3, urls.Length)
    Assert.Equal("https://cdn.example.com/a.bin", urls[0])
    Assert.Equal("magnet:?xt=urn:btih:abc", urls[1])
    Assert.Equal("https://x.test/video.m3u8", urls[2])

[<Fact>]
let ``links sources falls back to the whole trimmed text`` () =
    Assert.Equal<string>([| "not-a-url" |], Links.sources "  not-a-url  ")
    Assert.Empty(Links.sources "   ")
