import { httpUrl, urlFileName, withExtension } from "./downloads.mjs";

const videoTypes = new Map([
  ["video/mp4", ".mp4"], ["video/webm", ".webm"], ["video/quicktime", ".mov"],
  ["video/x-matroska", ".mkv"], ["video/ogg", ".ogv"],
]);
const hlsTypes = new Set(["application/vnd.apple.mpegurl", "application/x-mpegurl", "audio/mpegurl", "audio/x-mpegurl"]);

export function videoCandidate(value, contentType = "", domVideo = false) {
  const url = httpUrl(value);
  if (!url) return null;
  const type = contentType.toLowerCase().split(";", 1)[0].trim();
  if (hlsTypes.has(type) || /\.m3u8$/i.test(url.pathname)) return { url: url.href, protocol: "hls" };
  if (/\.(m4s|cmfv|ts|m2ts|mpd)$/i.test(url.pathname) || ["video/mp2t", "application/dash+xml"].includes(type)) return null;

  const ext = /\.(mp4|webm|mov|mkv|ogg|ogv)$/i.exec(url.pathname)?.[0].toLowerCase() || videoTypes.get(type);
  if (!ext && (!domVideo || (type && !type.startsWith("video/")))) return null;
  return { url: url.href, protocol: "http", extension: ext || "" };
}

function attributes(value) {
  const result = new Map();
  for (const match of value.matchAll(/(?:^|,)\s*([A-Z0-9-]+)\s*=\s*(?:"([^"]*)"|([^,]*))/gu)) {
    result.set(match[1], (match[2] ?? match[3]).trim());
  }
  return result;
}

function checkKey(attrs, base) {
  const method = attrs.get("METHOD");
  if (method === "NONE") return;
  if (method !== "AES-128" || (attrs.has("KEYFORMAT") && attrs.get("KEYFORMAT") !== "identity")) {
    throw new Error("此 HLS 使用 DRM 或 Ray 不支持的加密方式。");
  }
  if (!httpUrl(attrs.get("URI"), base)) throw new Error("HLS 播放列表没有可用的 HTTP(S) 密钥地址。");
}

export function parsePlaylist(text, playlistUrl) {
  const base = httpUrl(playlistUrl);
  const lines = text.replace(/^\uFEFF/u, "").split(/\r?\n/u).map((line) => line.trim()).filter(Boolean);
  if (!base || lines.shift() !== "#EXTM3U") throw new Error("网址未返回有效的 HLS 播放列表。");

  const variants = new Map();
  const audioGroups = new Set();
  let stream;
  let endList = false;
  let duration = false;
  let segment;
  let map;
  let hasByteRange = false;
  let mapsChange = false;
  let hasEncryption = false;

  for (const line of lines) {
    const separator = line.indexOf(":");
    const tag = separator === -1 ? line : line.slice(0, separator);
    const value = separator === -1 ? "" : line.slice(separator + 1);
    switch (tag) {
      case "#EXT-X-STREAM-INF":
        stream = attributes(value);
        break;
      case "#EXT-X-MEDIA": {
        const attrs = attributes(value);
        if (attrs.get("TYPE") === "AUDIO" && attrs.get("GROUP-ID") && attrs.get("URI")) audioGroups.add(attrs.get("GROUP-ID"));
        break;
      }
      case "#EXT-X-SESSION-KEY":
      case "#EXT-X-KEY": {
        const attrs = attributes(value);
        checkKey(attrs, base);
        hasEncryption ||= attrs.get("METHOD") !== "NONE";
        break;
      }
      case "#EXT-X-ENDLIST":
        endList = true;
        break;
      case "#EXT-X-BYTERANGE":
        hasByteRange = true;
        break;
      case "#EXT-X-MAP": {
        const attrs = attributes(value);
        const uri = httpUrl(attrs.get("URI"), base);
        if (!uri) throw new Error("HLS 播放列表没有可用的 HTTP(S) 初始化片段。");
        hasByteRange ||= attrs.has("BYTERANGE");
        mapsChange ||= !!map && map.href !== uri.href;
        map = uri;
        break;
      }
      case "#EXTINF":
        duration = true;
        break;
      default: {
        if (line.startsWith("#")) break;
        const uri = httpUrl(line, base);
        if (stream) {
          const resolution = /^(\d+)x(\d+)$/u.exec(stream.get("RESOLUTION") || "");
          const bandwidth = Number.parseInt(stream.get("BANDWIDTH"), 10) || 0;
          if (uri) variants.set(uri.href, { url: uri.href, width: Number(resolution?.[1] || 0), height: Number(resolution?.[2] || 0), bandwidth, audioGroup: stream.get("AUDIO") });
          stream = undefined;
        } else if (duration) {
          if (!uri) throw new Error("HLS 包含无法下载的非 HTTP(S) 片段。");
          segment ||= uri;
          duration = false;
        }
      }
    }
  }

  if (variants.size) {
    const choices = [...variants.values()].map(({ audioGroup, ...variant }) => ({ ...variant, separateAudio: audioGroups.has(audioGroup) }));
    return { variants: choices.sort((a, b) => b.height - a.height || b.bandwidth - a.bandwidth) };
  }
  if (!segment) throw new Error("HLS 播放列表中没有可下载的视频片段或普通清晰度选项。");
  if (!endList) throw new Error("此 HLS 尚未结束，Ray 当前支持点播。");
  if (hasByteRange || mapsChange || (map && hasEncryption)) throw new Error("Ray 当前不支持此 HLS 片段布局。");
  if (!map && /\.(aac|mp3|ac3|ec3)$/i.test(segment.pathname)) throw new Error("这是单独的 HLS 音轨。");
  return { extension: map && !/\.(ts|m2ts)$/i.test(segment.pathname) ? ".mp4" : ".ts" };
}

export function qualityLabel({ width, height, bandwidth }) {
  const dimensions = height ? `${height}p（${width} × ${height}）` : "分辨率未知";
  return bandwidth > 0 ? `${dimensions} · ${(bandwidth / 1_000_000).toFixed(2)} Mbps` : dimensions;
}

export function directFileName(candidate, title) {
  const fromUrl = urlFileName(candidate.url);
  if (/\.(mp4|webm|mov|mkv|ogg|ogv)$/i.test(fromUrl)) return fromUrl;
  return withExtension(title || fromUrl, candidate.extension || "");
}

export async function chosenHls(current, variantUrl, title, inspect) {
  let media = current;
  if (current.variants) {
    const variant = current.variants.find(({ url, separateAudio }) => url === variantUrl && !separateAudio);
    if (!variant) throw new Error("请选择可下载的清晰度。");
    media = await inspect(variant.url, current.requestUrl || current.url);
    if (media.variants) throw new Error("Ray 当前不支持多层 HLS 主播放列表。");
  }
  return { url: media.requestUrl || media.url, fileName: withExtension(title || urlFileName(media.url), media.extension), protocol: "hls" };
}
