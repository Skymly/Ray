module Ray.Tests.TrackerListTests

open Xunit
open Ray.Torrent

[<Fact>]
let ``parse drops blank lines and comments`` () =
    let text =
        "# comment line\n"
        + "udp://tracker.opentrackr.org:1337/announce\n"
        + "\n"
        + "  # indented comment\n"
        + "udp://open.stealth.si:80/announce\n"

    let urls = TrackerList.parse text
    Assert.Equal(2, urls.Length)
    Assert.Equal("udp://tracker.opentrackr.org:1337/announce", urls[0])
    Assert.Equal("udp://open.stealth.si:80/announce", urls[1])

[<Fact>]
let ``parse deduplicates identical urls`` () =
    let text =
        "udp://tracker.opentrackr.org:1337/announce\n"
        + "udp://tracker.opentrackr.org:1337/announce\n"

    let urls = TrackerList.parse text
    Assert.Equal(1, urls.Length)

[<Fact>]
let ``parse rejects unparseable and unknown schemes`` () =
    let text =
        "not a uri\n"
        + "wss://tracker.example/announce\n"
        + "udp://open.stealth.si:80/announce\n"

    let urls = TrackerList.parse text
    Assert.Equal(1, urls.Length)
    Assert.Equal("udp://open.stealth.si:80/announce", urls[0])
