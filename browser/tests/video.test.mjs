import assert from "node:assert/strict";
import test from "node:test";
import { chosenHls, parsePlaylist, qualityLabel, videoCandidate } from "../video.mjs";

test("finds progressive and HLS resources without treating blobs or common segments as videos", () => {
  assert.deepEqual(videoCandidate("https://example.org/stream?token=test#anchor", "application/vnd.apple.mpegurl; charset=utf-8"), {
    url: "https://example.org/stream?token=test", protocol: "hls",
  });
  assert.deepEqual(videoCandidate("https://example.org/file?id=42", "video/mp4"), {
    url: "https://example.org/file?id=42", protocol: "http", extension: ".mp4",
  });
  for (const url of ["blob:https://example.org/file", "https://example.org/manifest.mpd", "https://example.org/segment.m4s", "https://example.org/segment.ts"]) {
    assert.equal(videoCandidate(url, "video/mp4", true), null);
  }
});

test("resolves HLS master children against the final playlist and submits the user's selected format", async () => {
  const requestUrl = "https://example.org/watch/master.m3u8";
  const url = "https://cdn.example.net/videos/master.m3u8";
  const text = `\uFEFF#EXTM3U\r\n
#EXT-X-MEDIA:TYPE=AUDIO,GROUP-ID="separate",URI="audio.m3u8"
#EXT-X-STREAM-INF:BANDWIDTH=1500000,RESOLUTION=1280x720,CODECS="avc1.4d401f,mp4a.40.2"
720/index.m3u8?format=ts
#EXT-X-STREAM-INF:BANDWIDTH=3200000,RESOLUTION=1920x1080
/hq/index.m3u8?format=mp4
#EXT-X-STREAM-INF:BANDWIDTH=900000,RESOLUTION=854x480,AUDIO="separate"
480/index.m3u8
`;
  const master = { ...parsePlaylist(text, url), url, requestUrl };
  assert.deepEqual(master.variants.map(({ height }) => height), [1080, 720, 480]);
  assert.equal(master.variants[0].url, "https://cdn.example.net/hq/index.m3u8?format=mp4");
  assert.equal(qualityLabel(master.variants[1]), "720p（1280 × 720） · 1.50 Mbps");
  assert.equal(master.variants[2].separateAudio, true);
  await assert.rejects(() => chosenHls(master, master.variants[2].url, "Concert", () => assert.fail()), /请选择可下载/u);
  await assert.rejects(() => chosenHls(master, "https://unrelated.org/forged.m3u8", "Concert", () => assert.fail()), /请选择可下载/u);

  const chosen = await chosenHls(master, master.variants[1].url, "Concert", async (url, parent) => {
    assert.equal(url, "https://cdn.example.net/videos/720/index.m3u8?format=ts");
    assert.equal(parent, requestUrl);
    const redirected = url + "&redirected=1";
    return { ...parsePlaylist("#EXTM3U\n#EXTINF:4,\nsegment.ts\n#EXT-X-ENDLIST", redirected), url: redirected, requestUrl: url };
  });
  assert.deepEqual(chosen, { url: master.variants[1].url, protocol: "hls", fileName: "Concert.ts" });
});

test("recognizes fragmented MP4 and fails clearly on live streams, DRM, and byte ranges", () => {
  const url = "https://example.org/index.m3u8";
  const playlist = (body) => parsePlaylist(`#EXTM3U\n${body}`, url);
  assert.deepEqual(playlist('#EXT-X-MAP:URI="init.mp4"\n#EXTINF:4,\nsegment.m4s\n#EXT-X-ENDLIST'), { extension: ".mp4" });
  assert.deepEqual(playlist('#EXT-X-KEY:METHOD=AES-128,URI="key",KEYFORMAT="identity"\n#EXTINF:4,\nsegment.ts\n#EXT-X-ENDLIST'), { extension: ".ts" });
  assert.throws(() => playlist("#EXTINF:4,\nsegment.ts"), /点播/u);
  assert.throws(() => playlist('#EXT-X-KEY:METHOD=SAMPLE-AES,URI="skd://protected"\n#EXTINF:4,\nsegment.ts\n#EXT-X-ENDLIST'), /DRM/u);
  assert.throws(() => playlist("#EXTINF:4,\n#EXT-X-BYTERANGE:100@0\nsegment.ts\n#EXT-X-ENDLIST"), /片段布局/u);
});
