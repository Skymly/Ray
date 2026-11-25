module Ray.Tests.TrackersTests

open MonoTorrent
open Xunit
open Ray.Torrent

[<Fact>]
let ``sanitize drops dead hosts and duplicates`` () =
    let urls =
        [| "udp://tracker.opentrackr.org:1337/announce"
           "udp://TRACKER.opentrackr.org:1337/announce"
           "udp://9.rarbg.com:2710/announce"
           "udp://tracker.publicbt.com:80/announce"
           "http://sukebei.tracker.wf:8888/announce"
           "udp://open.demonii.com:1337/announce" |]

    let kept = Trackers.sanitize urls
    Assert.Equal(2, kept.Length)
    Assert.Equal("udp://tracker.opentrackr.org:1337/announce", kept[0])
    Assert.Equal("http://sukebei.tracker.wf:8888/announce", kept[1])

[<Fact>]
let ``sanitize caps announce list`` () =
    let urls =
        [| for i in 1 .. 20 -> $"udp://tracker{i}.example:1337/announce" |]

    let kept = Trackers.sanitize urls
    Assert.Equal(Trackers.maxAnnounce, kept.Length)
    Assert.Equal("udp://tracker1.example:1337/announce", kept[0])
    Assert.Equal($"udp://tracker{Trackers.maxAnnounce}.example:1337/announce", kept[Trackers.maxAnnounce - 1])

[<Fact>]
let ``sanitize treats http and udp on the same host as distinct`` () =
    let kept =
        Trackers.sanitize
            [| "udp://tracker.openbittorrent.com:80/announce"
               "http://tracker.openbittorrent.com:80/announce" |]

    Assert.Equal(2, kept.Length)

[<Fact>]
let ``sanitize drops unparseable and unknown schemes`` () =
    let kept =
        Trackers.sanitize
            [| "not a uri"
               "wss://tracker.example/announce"
               "udp://open.stealth.si:80/announce" |]

    Assert.True((kept = [| "udp://open.stealth.si:80/announce" |]))

[<Fact>]
let ``missing skips trackers already on the magnet`` () =
    let existing =
        [| "udp://tracker.opentrackr.org:1337/announce"
           "udp://open.stealth.si:80/announce"
           "udp://exodus.desync.com:6969/announce"
           "udp://tracker.torrent.eu.org:451/announce" |]

    let toAdd = Trackers.missing Trackers.extra existing

    // Everything in extra that is not already on the magnet should be returned.
    Assert.All(toAdd, fun u -> Assert.DoesNotContain(u, existing))
    Assert.Contains("udp://tracker.openbittorrent.com:6969/announce", toAdd)
    Assert.Contains("http://tracker.openbittorrent.com:80/announce", toAdd)
    Assert.Equal(Trackers.extra.Length - existing.Length, toAdd.Length)

[<Fact>]
let ``sanitizeMagnet strips the bloated public tracker dump`` () =
    let magnet =
        "magnet:?xt=urn:btih:69aa71239f45d7a6bd2132abc52d46760cdee148&dn=KAWD-795&xl=5309311682"
        + "&tr=http://sukebei.tracker.wf:8888/announce"
        + "&tr=udp://tracker.opentrackr.org:1337/announce"
        + "&tr=http://tracker.vanitycore.co:6969/announce"
        + "&tr=udp://9.rarbg.com:2710/announce"
        + "&tr=udp://tracker.publicbt.com:80/announce"
        + "&tr=udp://open.demonii.com:1337/announce"
        + "&tr=udp://tracker.ccc.de:80/announce"
        + "&tr=udp://tracker.coppersurfer.tk:6969/announce"
        + "&tr=udp://open.stealth.si:80/announce"
        + "&tr=udp://exodus.desync.com:6969/announce"
        + "&tr=udp://tracker.torrent.eu.org:451/announce"

    let parsed = MagnetLink.Parse magnet
    let sanitized = Trackers.sanitizeMagnet parsed
    Assert.Equal(parsed.InfoHashes, sanitized.InfoHashes)
    Assert.Equal(parsed.Name, sanitized.Name)
    Assert.Equal(parsed.Size, sanitized.Size)
    Assert.True(sanitized.AnnounceUrls.Count <= Trackers.maxAnnounce)
    // Magnet's own (non-dead) trackers come first.
    Assert.Equal("http://sukebei.tracker.wf:8888/announce", sanitized.AnnounceUrls[0])
    Assert.Contains("udp://tracker.opentrackr.org:1337/announce", sanitized.AnnounceUrls)
    Assert.Contains("udp://tracker.openbittorrent.com:6969/announce", sanitized.AnnounceUrls)
    Assert.DoesNotContain("udp://9.rarbg.com:2710/announce", sanitized.AnnounceUrls)
    Assert.DoesNotContain("udp://tracker.publicbt.com:80/announce", sanitized.AnnounceUrls)
