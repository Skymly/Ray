import { qualityLabel } from "./video.mjs";

const status = document.querySelector("#status");
const videos = document.querySelector("#videos");
const notice = document.querySelector("#notice");
const [tab] = await chrome.tabs.query({ active: true, currentWindow: true });

document.querySelector("#settings").addEventListener("click", () => chrome.runtime.openOptionsPage());

async function send(action, fields = {}) {
  const reply = await chrome.runtime.sendMessage({ action, tabId: tab?.id, ...fields });
  if (!reply?.ok) throw new Error(reply?.error || "扩展暂不可用，请重新打开。");
  return reply;
}

function element(name, content) {
  const item = document.createElement(name);
  if (content) item.textContent = content;
  return item;
}

function render({ url, protocol }) {
  const card = element("section");
  const address = new URL(url);
  const hls = protocol === "hls";
  card.className = "video";
  const name = element("strong", address.pathname.split("/").pop() || "视频");
  name.title = address.origin + address.pathname;
  const description = element("small", `${hls ? "HLS" : "视频文件"} · ${address.host}`);
  const credentials = element("details");
  credentials.append(element("summary", "请求授权"));
  const authorization = element("input");
  authorization.type = "password";
  authorization.autocomplete = "off";
  authorization.placeholder = "Authorization（可选）";
  authorization.setAttribute("aria-label", "Authorization（可选）");
  credentials.append(authorization);

  const controls = element("div");
  controls.className = "controls";
  const select = element("select");
  select.hidden = true;
  select.setAttribute("aria-label", "清晰度");
  const button = element("button", hls ? "查看清晰度" : "发送到 Ray");
  const feedback = element("p");
  feedback.className = "feedback";
  feedback.setAttribute("role", "status");
  controls.append(select, button);
  card.append(name, description, credentials, controls, feedback);
  videos.append(card);

  let inspected = !hls;
  let submitted = false;
  authorization.addEventListener("input", () => {
    if (hls && !submitted) {
      inspected = false;
      select.hidden = true;
      select.replaceChildren();
      button.textContent = "查看清晰度";
    }
  });
  button.addEventListener("click", async () => {
    button.disabled = true;
    authorization.disabled = true;
    feedback.textContent = "";
    try {
      if (!inspected) {
        const reply = await send("inspect", { url, authorization: authorization.value });
        select.replaceChildren();
        for (const variant of reply.variants) {
          const option = element("option", `${qualityLabel(variant)}${variant.separateAudio ? " · 独立音轨，暂不支持" : ""}`);
          option.value = variant.url;
          option.disabled = variant.separateAudio;
          select.append(option);
        }
        if (reply.variants.length && !reply.variants.some((variant) => !variant.separateAudio)) {
          select.hidden = false;
          throw new Error("可用清晰度都需要单独下载音轨，Ray 当前无法合并。");
        }
        select.hidden = !reply.variants.length;
        if (reply.extension) feedback.textContent = `可下载点播 · ${reply.extension.slice(1).toUpperCase()}`;
        inspected = true;
        button.textContent = "发送到 Ray";
      } else {
        await send("add", { url, variantUrl: select.value, authorization: authorization.value });
        authorization.value = "";
        submitted = true;
        select.disabled = true;
        button.textContent = "已发送";
        feedback.textContent = "Ray 已接收任务。";
      }
    } catch (error) {
      if (!inspected && select.hidden) select.replaceChildren();
      feedback.textContent = error.message;
    } finally {
      authorization.disabled = submitted;
      button.disabled = submitted;
    }
  });
}

const storedNotice = await chrome.storage.session.get("lastNotice");
if (storedNotice.lastNotice) {
  notice.textContent = storedNotice.lastNotice;
  notice.hidden = false;
  await chrome.storage.session.remove("lastNotice");
  await chrome.action.setBadgeText({ text: "" });
}

try {
  const reply = await send("scan");
  if (reply.candidates.length) {
    status.textContent = reply.protectedMedia ? "已略过检测到的受保护视频。" : "";
    reply.candidates.forEach(render);
  } else {
    status.textContent = reply.protectedMedia
      ? "检测到受保护视频。Ray 支持普通视频文件和 HLS 点播。"
      : "未发现可下载项。请先播放视频，再重新打开扩展。";
  }
} catch (error) {
  status.textContent = error.message;
}
