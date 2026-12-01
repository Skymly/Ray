import { browserHeaders, canTakeOver, cookieHeader, defaults, downloadObservation, fileName, handoffDownload, header, httpUrl } from "./downloads.mjs";
import { chosenHls, directFileName, parsePlaylist, videoCandidate } from "./video.mjs";

const host = "com.skymly.ray";
const menu = "ray-send-link";
const maxAge = 120_000;
const observations = new Map();
const mediaByTab = new Map();
const videoSessions = new Map();
const handoffs = new Map();
const downloadFilter = { urls: ["http://*/*", "https://*/*"], types: ["main_frame", "sub_frame", "xmlhttprequest", "media", "object", "other"] };
let settings = { ...defaults, enabled: false };
const settingsReady = chrome.storage.local.get(defaults).then((value) => { settings = value; });

async function native(action, context = {}) {
  let reply;
  try {
    reply = await chrome.runtime.sendNativeMessage(host, { version: 1, action, ...context });
  } catch {
    throw new Error("无法连接 Ray。请打开 Ray 并检查本地桥接是否已配置。");
  }
  if (reply?.ok !== true) throw new Error(typeof reply?.error === "string" ? reply.error : "Ray 未确认请求。请检查桌面应用。");
  return reply;
}

async function showNotice(message) {
  await Promise.allSettled([
    chrome.storage.session.set({ lastNotice: message }),
    chrome.action.setBadgeText({ text: "!" }),
    chrome.notifications.create({ type: "basic", title: "Ray 下载助手", message, iconUrl: "icon.png" }),
  ]);
}

function clearTab(tabId) {
  mediaByTab.delete(tabId);
  videoSessions.delete(tabId);
  for (const [key, request] of observations) {
    if (request.tabId === tabId) observations.delete(key);
  }
}

function trim(map, limit) {
  while (map.size > limit) map.delete(map.keys().next().value);
}

function freshRequests() {
  const cutoff = Date.now() - maxAge;
  for (const [id, observation] of observations) {
    if (observation.time < cutoff) observations.delete(id);
  }
  return [...observations.values()];
}

function rememberRequest(details) {
  if (!settings.enabled || (details.initiator && !httpUrl(details.initiator))) return;
  const url = httpUrl(details.url);
  if (!url) return;
  const headers = browserHeaders(details.requestHeaders);
  const key = `${details.requestId}\n${url.href}`;
  observations.delete(key);
  observations.set(key, {
    tabId: details.tabId,
    frameId: details.frameId,
    url: url.href,
    time: details.timeStamp,
    method: details.method,
    headers: details.method === "GET" ? headers : { referer: headers.referer },
  });
  trim(observations, 350);
}

function rememberMedia(details) {
  if (!settings.enabled || details.tabId < 0 || details.method !== "GET" || details.statusCode < 200 || details.statusCode >= 300) return;
  const candidate = videoCandidate(details.url, header(details.responseHeaders, "content-type"));
  if (!candidate) return;
  const list = mediaByTab.get(details.tabId) || new Map();
  list.delete(candidate.url);
  list.set(candidate.url, { ...candidate, frameId: details.frameId, time: details.timeStamp });
  trim(list, 40);
  mediaByTab.delete(details.tabId);
  mediaByTab.set(details.tabId, list);
  trim(mediaByTab, 24);
}

function observedHeaders(tabId, frameId, url) {
  const matches = freshRequests().filter((request) => request.tabId === tabId && request.frameId === frameId && request.method === "GET" && request.url === url);
  return matches.at(-1)?.headers;
}

async function requestContext(url, { tabId, frameId, pageUrl, parentUrl, authorization }) {
  const target = httpUrl(url);
  const page = httpUrl(pageUrl);
  const parent = httpUrl(parentUrl);
  const own = observedHeaders(tabId, frameId, target.href);
  const inherited = parent?.origin === target.origin ? observedHeaders(tabId, frameId, parent.href) : undefined;
  const samePage = page?.origin === target.origin;
  let cookie = own?.cookie || "";

  // For a new link, consult the tab's cookie store for matching paths only on the same origin.
  if (!own && samePage) {
    try {
      const stores = await chrome.cookies.getAllCookieStores();
      const storeId = stores.find(({ tabIds }) => tabIds.includes(tabId))?.id;
      if (storeId) cookie = cookieHeader(await chrome.cookies.getAll({ url: target.href, storeId }));
    } catch { /* A user may have restricted site access in Chrome or Edge. */ }
  }

  return {
    url: target.href,
    cookie,
    referer: own ? own.referer : inherited?.referer || (samePage ? `${page.origin}/` : ""),
    userAgent: own?.userAgent || navigator.userAgent,
    authorization: authorization || (own ? own.authorization : inherited?.authorization) || "",
  };
}

function scanPageMedia() {
  const videos = [...document.querySelectorAll("video")];
  const protectedMedia = videos.some((video) => !!video.mediaKeys);
  const sources = videos.filter((video) => !video.mediaKeys).flatMap((video) => [
    { url: video.currentSrc, type: "" },
    { url: video.src, type: "" },
    ...[...video.querySelectorAll("source[src]")].map((source) => ({ url: source.src, type: source.type })),
  ]);
  return { sources: sources.slice(0, 40), protectedMedia };
}

async function scan(tab) {
  const candidates = new Map();
  const protectedFrames = new Set();
  const frames = await chrome.scripting.executeScript({ target: { tabId: tab.id, allFrames: true }, func: scanPageMedia });
  for (const { frameId, result } of frames) {
    if (!result) continue;
    if (result.protectedMedia) protectedFrames.add(frameId);
    for (const { url, type } of result.sources) {
      const candidate = videoCandidate(url, type, true);
      if (candidate) candidates.set(candidate.url, { ...candidate, frameId });
    }
  }
  const cutoff = Date.now() - maxAge;
  for (const [url, candidate] of mediaByTab.get(tab.id) || []) {
    if (candidate.time >= cutoff && !protectedFrames.has(candidate.frameId)) candidates.set(url, candidate);
  }
  const pageUrl = httpUrl(tab.url)?.href;
  trim(candidates, 40);
  videoSessions.set(tab.id, { pageUrl, candidates, inspections: new Map() });
  trim(videoSessions, 24);
  return { candidates: [...candidates.values()].map(({ url, protocol }) => ({ url, protocol })), protectedMedia: protectedFrames.size > 0 };
}

function authorizationValue(value) {
  if (typeof value !== "string" || value.length > 16384 || /\p{Cc}/u.test(value)) {
    throw new Error("Authorization 必须是有效的单行请求头值。");
  }
  return value.trim();
}

async function processMessage(message) {
  await settingsReady;
  if (message.action === "ping") return native("ping");
  if (!settings.enabled) throw new Error("Ray 下载助手已停用。可在扩展设置中启用。");
  const tab = await chrome.tabs.get(message.tabId);
  const pageUrl = httpUrl(tab.url)?.href;
  if (!pageUrl || tab.incognito) throw new Error("请在普通 HTTP(S) 网页上打开 Ray 下载助手。");
  if (message.action === "scan") return scan(tab);

  const session = videoSessions.get(tab.id);
  const candidate = session?.candidates.get(message.url);
  if (!candidate || session.pageUrl !== pageUrl) throw new Error("网页已变更。请重新打开 Ray 下载助手。");

  const authorization = authorizationValue(message.authorization ?? "");
  const sourceOrigin = httpUrl(candidate.url).origin;
  const context = (url, parentUrl) => requestContext(url, {
    tabId: tab.id,
    frameId: candidate.frameId,
    pageUrl,
    parentUrl,
    authorization: httpUrl(url).origin === sourceOrigin ? authorization : "",
  });
  const inspect = async (url, parentUrl) => {
    const reply = await native("inspectHls", await context(url, parentUrl));
    if (!httpUrl(reply.url) || typeof reply.text !== "string") throw new Error("Ray 未返回可用的 HLS 播放列表。");
    return { ...parsePlaylist(reply.text, reply.url), url: reply.url, requestUrl: url };
  };

  if (message.action === "inspect" && candidate.protocol === "hls") {
    const inspected = await inspect(candidate.url);
    session.inspections.set(candidate.url, inspected);
    return { variants: inspected.variants || [], extension: inspected.extension };
  }
  if (message.action === "add") {
    if (candidate.protocol === "http") {
      return native("add", { ...await context(candidate.url), protocol: "http", fileName: directFileName(candidate, tab.title) });
    }
    const inspected = session.inspections.get(candidate.url);
    if (!inspected) throw new Error("请先查看此 HLS 播放列表的清晰度。");
    const selected = await chosenHls(inspected, message.variantUrl, tab.title, inspect);
    return native("add", { ...await context(selected.url, inspected.requestUrl), ...selected });
  }
  throw new Error("不支持的扩展操作。");
}

async function autoTakeover(id) {
  await settingsReady;
  if (!settings.enabled || !settings.automatic || handoffs.has(id)) return;
  const [item] = await chrome.downloads.search({ id });
  if (!item || !canTakeOver(item, settings) || handoffs.has(id)) return;
  const observation = downloadObservation(item, freshRequests());
  if (!observation) return;

  handoffs.set(id, true);
  trim(handoffs, 200);
  try {
    await handoffDownload(item, {
      url: observation.url,
      fileName: fileName(item.filename),
      protocol: "http",
      ...observation.headers,
      userAgent: observation.headers.userAgent || navigator.userAgent,
    }, {
      pause: (downloadId) => chrome.downloads.pause(downloadId),
      search: (query) => chrome.downloads.search(query),
      send: (payload) => native("add", payload),
      cancel: (downloadId) => chrome.downloads.cancel(downloadId),
      resume: (downloadId) => chrome.downloads.resume(downloadId),
      notify: showNotice,
    });
  } catch {
    handoffs.delete(id);
  }
}

chrome.runtime.onInstalled.addListener(() => {
  settingsReady.then(() => {
    chrome.contextMenus.removeAll(() => chrome.contextMenus.create({ id: menu, title: "使用 Ray 下载链接", contexts: ["link"], targetUrlPatterns: downloadFilter.urls, enabled: settings.enabled }));
  });
});

chrome.storage.onChanged.addListener((changes, area) => {
  if (area !== "local") return;
  for (const key of Object.keys(defaults)) {
    if (changes[key]) settings[key] = changes[key].newValue ?? defaults[key];
  }
  if (changes.enabled) {
    chrome.contextMenus.update(menu, { enabled: settings.enabled }, () => { void chrome.runtime.lastError; });
    if (!settings.enabled) {
      observations.clear();
      mediaByTab.clear();
      videoSessions.clear();
    }
  }
});

chrome.contextMenus.onClicked.addListener(async (info, tab) => {
  await settingsReady;
  const url = httpUrl(info.linkUrl);
  if (info.menuItemId !== menu || !settings.enabled || !url || !Number.isInteger(tab?.id) || tab.incognito) return;
  try {
    const context = await requestContext(url.href, { tabId: tab.id, frameId: info.frameId ?? 0, pageUrl: info.frameUrl || info.pageUrl });
    await native("add", { ...context, protocol: videoCandidate(url.href)?.protocol || "http" });
  } catch (error) {
    await showNotice(`链接仍在原网页。${error.message}`);
  }
});

chrome.webRequest.onSendHeaders.addListener((details) => { void settingsReady.then(() => rememberRequest(details)); }, downloadFilter, ["requestHeaders", "extraHeaders"]);
chrome.webRequest.onHeadersReceived.addListener((details) => { void settingsReady.then(() => rememberMedia(details)); }, downloadFilter, ["responseHeaders"]);
chrome.tabs.onUpdated.addListener((id, change) => { if (change.url) clearTab(id); });
chrome.tabs.onRemoved.addListener(clearTab);
chrome.downloads.onCreated.addListener(({ id }) => { void autoTakeover(id).catch(() => {}); });
chrome.downloads.onChanged.addListener(({ id, filename, finalUrl }) => {
  if (filename || finalUrl) void autoTakeover(id).catch(() => {});
});

chrome.runtime.onMessage.addListener((message, sender, reply) => {
  const page = message?.action === "ping" ? "options.html" : "popup.html";
  if (sender.id !== chrome.runtime.id || sender.url !== chrome.runtime.getURL(page)) return false;
  processMessage(message).then((result) => reply({ ...result, ok: true }), (error) => reply({ ok: false, error: error.message }));
  return true;
});
