export const defaults = {
  enabled: true,
  automatic: false,
  extensions: "zip, 7z, rar, exe, msi, iso, pdf, mp4, mkv, webm",
  excludedHosts: "",
};

export function httpUrl(value, base) {
  if (typeof value !== "string" || !value.trim()) return null;
  try {
    const url = new URL(value, base);
    if (!["http:", "https:"].includes(url.protocol) || url.username || url.password) return null;
    url.hash = "";
    return url;
  } catch {
    return null;
  }
}

export function fileName(value) {
  return (value || "").split(/[/\\]/).pop().replace(/[<>:"|?*\u0000-\u001f\u007f]/g, "_").trim();
}

export function urlFileName(url) {
  const basename = httpUrl(url)?.pathname.split("/").pop() || "";
  let decoded = basename;
  try { decoded = decodeURIComponent(basename); } catch { /* Keep invalid escapes verbatim. */ }
  return fileName(decoded);
}

export function withExtension(name, ext) {
  const stem = fileName(name).replace(/\.(?:m3u8?|ts|mp4|webm|mov|mkv|ogg|ogv)$/i, "") || "视频";
  return `${stem.slice(0, 150)}${ext}`;
}

function entries(value) {
  return new Set(value.toLowerCase().split(/[,;\s]+/u).map((token) => token.replace(/^\./, "")).filter(Boolean));
}

export function canTakeOver(item, settings) {
  if (!settings.enabled || !settings.automatic || item.incognito || item.byExtensionId || item.paused || item.state !== "in_progress") return false;
  if (item.danger && item.danger !== "safe") return false;
  const url = httpUrl(item.finalUrl || item.url);
  const original = httpUrl(item.url);
  if (!url || !original) return false;

  const excluded = [...entries(settings.excludedHosts)].map((host) => httpUrl(`https://${host}`)?.hostname.replace(/\.$/u, ""));
  if ([url, original].some(({ hostname }) => {
    const canonical = hostname.replace(/\.$/u, "");
    return excluded.some((host) => host && (canonical === host || canonical.endsWith(`.${host}`)));
  })) return false;

  const name = fileName(item.filename) || urlFileName(url.href);
  const extension = /\.([a-z\d]+)$/i.exec(name)?.[1];
  return !!extension && entries(settings.extensions).has(extension.toLowerCase());
}

export function header(headers, name) {
  return headers?.find((entry) => entry.name.toLowerCase() === name)?.value || "";
}

function clean(value, maxLength) {
  return typeof value === "string" && value.length <= maxLength && !/\p{Cc}/u.test(value) ? value : "";
}

export function browserHeaders(headers) {
  return {
    cookie: clean(header(headers, "cookie"), 16384),
    referer: httpUrl(clean(header(headers, "referer"), 8192))?.href || "",
    userAgent: clean(header(headers, "user-agent"), 2048),
    authorization: clean(header(headers, "authorization"), 16384),
  };
}

export function cookieHeader(cookies) {
  const value = cookies
    .filter(({ name, value }) => /^[!#$%&'*+\-.^_`|~\w]+$/u.test(name) && /^[\x21\x23-\x2b\x2d-\x3a\x3c-\x5b\x5d-\x7e]*$/u.test(value))
    .map(({ name, value }) => `${name}=${value}`).join("; ");
  return clean(value, 16384);
}

export function downloadObservation(item, observations) {
  const url = httpUrl(item.finalUrl || item.url)?.href;
  const referrer = httpUrl(item.referrer);
  const started = Date.parse(item.startTime);
  if (!url || !Number.isFinite(started)) return null;

  // The Downloads API has no tab ID or HTTP method. Never guess among concurrent requests.
  const matches = observations.filter((request) => {
    if (request.url !== url || Math.abs(request.time - started) > 30_000) return false;
    const observedReferrer = httpUrl(request.headers.referer);
    if (!referrer || !observedReferrer) return !referrer && !observedReferrer;
    return referrer.href === observedReferrer.href || observedReferrer.href === `${referrer.origin}/`;
  });
  return matches.length === 1 && matches[0].method === "GET" ? matches[0] : null;
}

export async function handoffDownload(item, context, { pause, search, send, cancel, resume, notify }) {
  try {
    await pause(item.id);
  } catch {
    // Chrome can finish a short download before it can be paused.
    return;
  }

  let accepted = false;
  try {
    const [current] = await search({ id: item.id });
    if (!current || current.state !== "in_progress" || !current.paused) return;
    accepted = (await send(context))?.ok === true;
  } catch {
    // Keep the browser download available on native or browser API failure.
  }

  if (accepted) {
    try { await cancel(item.id); } catch {
      await notify("Ray 已接收任务。请在浏览器下载列表中检查暂留的原下载。");
    }
  } else {
    let resumed = false;
    try {
      await resume(item.id);
      resumed = true;
    } catch { /* The browser still has the existing download entry. */ }
    await notify(resumed
      ? "Ray 未接收任务，已恢复浏览器下载。请检查 Ray 和本地桥接配置。"
      : "Ray 未接收任务。请在浏览器下载列表中继续原下载。");
  }
}
