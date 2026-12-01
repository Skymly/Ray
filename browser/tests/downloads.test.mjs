import assert from "node:assert/strict";
import test from "node:test";
import { browserHeaders, canTakeOver, cookieHeader, defaults, downloadObservation, handoffDownload } from "../downloads.mjs";

const file = {
  id: 1,
  url: "https://files.example.org/download?id=42",
  finalUrl: "https://cdn.example.net/package.zip",
  filename: "C:\\Downloads\\package.ZIP",
  referrer: "https://app.example.org/export/42",
  startTime: "2026-12-02T11:00:00.000Z",
  state: "in_progress",
  danger: "safe",
};

test("automatic takeover is opt-in and honors both endpoints, extension and state", () => {
  const enabled = { ...defaults, automatic: true };
  assert.equal(canTakeOver(file, defaults), false);
  assert.equal(canTakeOver(file, enabled), true);
  assert.equal(canTakeOver(file, { ...enabled, extensions: "pdf" }), false);
  assert.equal(canTakeOver(file, { ...enabled, excludedHosts: "example.org" }), false);
  assert.equal(canTakeOver(file, { ...enabled, excludedHosts: "example.net" }), false);
  assert.equal(canTakeOver({ ...file, finalUrl: "https://cdn.example.net./package.zip" }, { ...enabled, excludedHosts: "example.net" }), false);
  assert.equal(canTakeOver(file, { ...enabled, excludedHosts: "EXAMPLE.NET." }), false);
  assert.equal(canTakeOver(file, { ...enabled, excludedHosts: "ample.org" }), true);
  assert.equal(canTakeOver({ ...file, state: "complete" }, enabled), false);
  assert.equal(canTakeOver({ ...file, incognito: true }, enabled), false);
  assert.equal(canTakeOver({ ...file, danger: "uncommon" }, enabled), false);
  assert.equal(canTakeOver({ ...file, url: "blob:https://app.example.org/42" }, enabled), false);
});

test("auto correlates only an unambiguous observed GET to the final URL", () => {
  const request = {
    url: file.finalUrl,
    method: "GET",
    time: Date.parse(file.startTime) - 5,
    headers: { referer: "https://app.example.org/", authorization: "Bearer first-tab" },
  };
  const otherPage = { ...request, headers: { referer: "https://unrelated.example/", authorization: "Bearer second-tab" } };
  assert.equal(downloadObservation(file, [request, otherPage]), request);
  assert.equal(downloadObservation(file, [request, { ...request }]), null);
  assert.equal(downloadObservation(file, [{ ...request, url: file.url }]), null);
  assert.equal(downloadObservation(file, [{ ...request, method: "POST" }]), null);
  assert.equal(downloadObservation(file, [{ ...request, time: request.time - 40_000 }]), null);
});

test("header extraction uses only replayable values and rejects line injection", () => {
  assert.deepEqual(browserHeaders([
    { name: "Cookie", value: "session=test" },
    { name: "User-Agent", value: "Ray Browser Fixture" },
    { name: "Referer", value: "https://files.example.org/app#fragment" },
    { name: "Authorization", value: "Bearer actual-token" },
    { name: "Proxy-Authorization", value: "must-not-forward" },
  ]), {
    cookie: "session=test",
    userAgent: "Ray Browser Fixture",
    referer: "https://files.example.org/app",
    authorization: "Bearer actual-token",
  });
  assert.equal(browserHeaders([{ name: "Authorization", value: "Bearer a\r\nX-Forged: b" }]).authorization, "");
  assert.equal(cookieHeader([{ name: "session", value: "a=b" }, { name: "evil;", value: "bad" }, { name: "invalid", value: "x\r\ny" }]), "session=a=b");
});

function simulate(options = {}) {
  const events = [];
  const context = { url: file.finalUrl, cookie: "file-session=1" };
  const api = {
    pause: async () => { events.push("pause"); if (options.finished) throw new Error("already complete"); },
    search: async () => [{ ...file, paused: true }],
    send: async (payload) => {
      assert.equal(payload, context);
      events.push("send");
      if (options.offline) throw new Error("native messaging disconnected");
      return { ok: options.accepted === true };
    },
    cancel: async () => { events.push("cancel"); },
    resume: async () => { events.push("resume"); if (options.cannotResume) throw new Error("cannot resume"); },
    notify: async (message) => { events.push(["notify", message]); },
  };
  return { events, run: () => handoffDownload(file, context, api) };
}

test("switches from browser to Ray only after positive acknowledgement", async () => {
  const active = simulate({ accepted: true });
  await active.run();
  assert.deepEqual(active.events, ["pause", "send", "cancel"]);

  const finished = simulate({ accepted: true, finished: true });
  await finished.run();
  assert.deepEqual(finished.events, ["pause"]);
});

test("resumes on rejection or native disconnect and tells user when manual resume is necessary", async () => {
  for (const options of [{}, { offline: true }, { offline: true, cannotResume: true }]) {
    const active = simulate(options);
    await active.run();
    assert.deepEqual(active.events.slice(0, 3), ["pause", "send", "resume"]);
    assert.equal(active.events[3][0], "notify");
    assert.match(active.events[3][1], options.cannotResume ? /继续原下载/u : /已恢复浏览器下载/u);
  }
});
