module Ray.Tests.MagnetMetadataTests

open System
open System.Text
open Xunit
open MonoTorrent
open Ray.Torrent

let private sampleMagnet =
    MagnetLink.Parse "magnet:?xt=urn:btih:69aa71239f45d7a6bd2132abc52d46760cdee148&dn=KAWD-795"

let private minimalTorrentBytes () =
    let pieces = String('a', 20)

    Encoding.ASCII.GetBytes(
        $"d8:announce13:http://x.com/4:infod6:lengthi1e4:name1:a12:piece lengthi16384e6:pieces20:{pieces}ee"
    )

[<Fact>]
let ``v1Hex is uppercase`` () =
    match MagnetMetadata.v1Hex sampleMagnet with
    | None -> Assert.Fail "expected v1 hash"
    | Some hex -> Assert.Equal("69AA71239F45D7A6BD2132ABC52D46760CDEE148", hex)

[<Fact>]
let ``cacheUrls embed the hex`` () =
    let urls = MagnetMetadata.cacheUrls "69AA71239F45D7A6BD2132ABC52D46760CDEE148"
    Assert.Equal(5, urls.Length)

    Assert.All(
        urls,
        fun u -> Assert.Contains("69AA71239F45D7A6BD2132ABC52D46760CDEE148", u, StringComparison.Ordinal)
    )

[<Fact>]
let ``tryLoad rejects html and junk`` () =
    let hashes = sampleMagnet.InfoHashes
    Assert.True((MagnetMetadata.tryLoad hashes (Encoding.ASCII.GetBytes "<html>nope</html>")).IsNone)
    Assert.True((MagnetMetadata.tryLoad hashes [||]).IsNone)
    Assert.True((MagnetMetadata.tryLoad hashes (Encoding.ASCII.GetBytes "not bencode")).IsNone)

[<Fact>]
let ``tryLoad accepts matching torrent and rejects other infohash`` () =
    let bytes = minimalTorrentBytes ()
    let torrent = Torrent.Load(ReadOnlySpan<byte> bytes)
    Assert.True((MagnetMetadata.tryLoad torrent.InfoHashes bytes).IsSome)
    Assert.True((MagnetMetadata.tryLoad sampleMagnet.InfoHashes bytes).IsNone)
