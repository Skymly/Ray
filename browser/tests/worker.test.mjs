import assert from "node:assert/strict";
import test from "node:test";

test("the worker allows only its popup to inspect known videos and scopes native playlist credentials", async () => {
  const listeners = {};
  const event = (name) => ({ addListener: (listener) => { listeners[name] = listener; } });
  const calls = [];
  const page = "https://origin.example/watch";
  const source = "https://origin.example/master.m3u8";
  const selected = "https://cdn.example/480.m3u8";
  const workerId = "fixture-extension";
  const tab = { id: 12, title: "Test Video", url: page };
  const extensionUrl = (file) => `chrome-extension://${workerId}/${file}`;
  globalThis.chrome = {
    storage: { local: { get: async (defaults) => defaults }, onChanged: event("settings") },
    runtime: {
      id: workerId,
      getURL: extensionUrl,
      onInstalled: event("install"),
      onMessage: event("message"),
      sendNativeMessage: async (host, request) => {
        assert.equal(host, "com.skymly.ray");
        assert.equal(request.version, 1);
        calls.push(request);
        if (request.action === "add") return { ok: true };
        if (request.url === source) return {
          ok: true, url: source,
          text: `#EXTM3U\n#EXT-X-STREAM-INF:RESOLUTION=854x480,BANDWIDTH=900000\n${selected}`,
        };
        if (request.url === selected) return {
          ok: true, url: selected,
          text: "#EXTM3U\n#EXTINF:1,\nsegment.ts\n#EXT-X-ENDLIST",
        };
        assert.fail("Unexpected native request");
      },
    },
    contextMenus: { onClicked: event("menu") },
    webRequest: { onSendHeaders: event("request"), onHeadersReceived: event("response") },
    tabs: { onRemoved: event("removed"), onUpdated: event("updated"), get: async () => tab },
    downloads: { onCreated: event("created"), onChanged: event("changed") },
    scripting: { executeScript: async () => [{ frameId: 0, result: { sources: [{ url: source, type: "" }], protectedMedia: false } }] },
    cookies: {
      getAllCookieStores: async () => [{ id: "correct-store", tabIds: [tab.id] }],
      getAll: async ({ url, storeId }) => {
        assert.equal(new URL(url).origin, new URL(page).origin);
        assert.equal(storeId, "correct-store");
        return [{ name: "first-party", value: "fixture" }];
      },
    },
  };
  await import("../worker.mjs");
  const sender = { id: workerId, url: extensionUrl("popup.html") };
  const send = (action, request = {}) => new Promise((reply) => {
    assert.equal(listeners.message({ tabId: tab.id, action, ...request }, sender, reply), true);
  });
  assert.equal(listeners.message({ action: "add" }, { ...sender, url: page }, () => assert.fail()), false);

  listeners.request({ requestId: "one", url: source, tabId: tab.id + 1, frameId: 0, timeStamp: Date.now(), method: "GET", requestHeaders: [{ name: "Authorization", value: "Bearer wrong-tab" }] });
  await send("scan");
  const inspected = await send("inspect", { url: source, authorization: "Bearer typed" });
  assert.equal(inspected.variants[0].url, selected);
  assert.deepEqual([calls[0].cookie, calls[0].referer, calls[0].authorization], ["first-party=fixture", "https://origin.example/", "Bearer typed"]);
  assert.equal((await send("inspect", { url: "https://forged.example/master.m3u8" })).ok, false);
  assert.equal((await send("add", { url: source, variantUrl: "https://forged.example/480.m3u8" })).ok, false);
  assert.equal((await send("add", { url: source, variantUrl: selected, authorization: "Bearer typed" })).ok, true);
  assert.equal(calls.length, 3);
  for (const payload of calls.slice(1)) {
    assert.equal(payload.url, selected);
    assert.equal(payload.cookie, "");
    assert.equal(payload.referer, "");
    assert.equal(payload.authorization, "");
  }
  assert.deepEqual([calls[2].fileName, calls[2].protocol], ["Test Video.ts", "hls"]);
  const linkUrl = "https://origin.example/archive.zip";
  await listeners.menu({ menuItemId: "ray-send-link", linkUrl, pageUrl: page }, tab);
  assert.deepEqual([calls[3].action, calls[3].url, calls[3].cookie, calls[3].protocol], ["add", linkUrl, "first-party=fixture", "http"]);
  listeners.updated(tab.id, { url: "https://new.example/" });
  assert.equal((await send("add", { url: source, variantUrl: selected })).ok, false);
});
