import { defaults } from "./downloads.mjs";

const form = document.querySelector("#settings");
const status = document.querySelector("#status");
const ping = document.querySelector("#ping");

form.addEventListener("submit", async (event) => {
  event.preventDefault();
  try {
    await chrome.storage.local.set({
      enabled: form.elements.enabled.checked,
      automatic: form.elements.automatic.checked,
      extensions: form.elements.extensions.value,
      excludedHosts: form.elements.excludedHosts.value,
    });
    status.textContent = "已保存设置。";
  } catch {
    status.textContent = "无法保存设置，请重试。";
  }
});

ping.addEventListener("click", async () => {
  ping.disabled = true;
  status.textContent = "正在连接 Ray…";
  try {
    const reply = await chrome.runtime.sendMessage({ action: "ping" });
    status.textContent = reply?.ok ? "已连接到运行中的 Ray。" : reply?.error || "未收到 Ray 的回应。";
  } catch {
    status.textContent = "无法测试连接，请重新打开设置。";
  } finally {
    ping.disabled = false;
  }
});

try {
  const settings = await chrome.storage.local.get(defaults);
  for (const [key, value] of Object.entries(settings)) {
    const field = form.elements[key];
    if (typeof value === "boolean") field.checked = value;
    else field.value = value;
  }
} catch {
  if (!status.textContent) status.textContent = "无法读取扩展设置，请重新打开设置。";
}
