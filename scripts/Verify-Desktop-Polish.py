"""Windows acceptance for the next-stage desktop features, using isolated data."""
import ctypes
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import runpy
import subprocess
import threading
import time
import uuid

import win32con
import win32gui
from pywinauto.application import Application

ROOT = Path(__file__).resolve().parents[1]
APP = Path(os.environ.get("RAY_VERIFY_EXECUTABLE", ROOT / "src/Ray.App/bin/Debug/net8.0/Ray.App.exe"))
COMMON = runpy.run_path(str(Path(__file__).with_name("Verify-Desktop.py")))
click_id = COMMON["click_id"]
show_tasks = COMMON["show_tasks"]
show_tools = COMMON["show_tools"]
toggle_control = COMMON["toggle_control"]


class RangeFixture(BaseHTTPRequestHandler):
    payload = bytes(range(256)) * 81920  # Five 4 MiB chunks.
    waiting = threading.Event()
    release = threading.Event()

    def do_GET(self):
        size = len(self.payload)
        first, last = (int(n) for n in self.headers["Range"].removeprefix("bytes=").split("-"))
        self.send_response(206)
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("ETag", '"ray-map"')
        self.send_header("Content-Range", f"bytes {first}-{last}/{size}")
        self.send_header("Content-Length", str(last - first + 1))
        self.end_headers()
        if first > 0:
            self.waiting.set()
            self.release.wait(timeout=60)
        self.wfile.write(memoryview(self.payload)[first:last + 1])

    def log_message(self, *_):
        pass


def resize_client(window, width, height):
    handle = window.wrapper_object().handle
    dpi = ctypes.windll.user32.GetDpiForWindow(handle)
    left, top, right, bottom = win32gui.GetWindowRect(handle)
    _, _, current_w, current_h = win32gui.GetClientRect(handle)
    win32gui.SetWindowPos(handle, 0, 0, 0, round(width * dpi / 96) + right - left - current_w,
                          round(height * dpi / 96) + bottom - top - current_h,
                          win32con.SWP_NOZORDER | win32con.SWP_NOMOVE)
    time.sleep(0.4)
    return dpi


def main():
    data = ROOT / "artifacts" / "acceptance" / uuid.uuid4().hex
    data.mkdir(parents=True)
    (data / "settings.json").write_text(json.dumps({"SaveDirectory": str(data / "downloads"), "ConnectionsPerTask": 2}), encoding="utf-8")
    env = {**os.environ, "RAY_DATA_DIRECTORY": str(data)}
    server = ThreadingHTTPServer(("127.0.0.1", 0), RangeFixture)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    process = subprocess.Popen([str(APP)], env=env)
    try:
        app = Application(backend="uia").connect(process=process.pid, timeout=20)
        window = app.window(title="Ray")
        window.wait("visible", timeout=20)
        click_id(window, "NavSettings")
        tray = window.child_window(auto_id="CloseToTray")
        tray.wait("visible", timeout=10)
        assert tray.iface_toggle.CurrentToggleState == 0
        toggle_control(window, "CloseToTray")
        window.child_window(title="保存设置", control_type="Button").invoke()
        time.sleep(0.3)
        win32gui.PostMessage(window.wrapper_object().handle, win32con.WM_CLOSE, 0, 0)
        window.wait_not("visible", timeout=5)
        assert process.poll() is None
        assert subprocess.run([str(APP)], env=env, timeout=8, check=True).returncode == 0
        window.wait("visible", timeout=5)
        toggle_control(window, "CloseToTray")
        theme = window.child_window(auto_id="ThemeMode", control_type="ComboBox")
        theme.select("浅色")
        window.child_window(title="保存设置", control_type="Button").invoke()
        time.sleep(0.4)
        window.capture_as_image().save(data / "light-settings.png")
        show_tasks(window)
        window.child_window(auto_id="DownloadUrl", control_type="Edit").iface_value.SetValue(
            f"http://127.0.0.1:{server.server_port}/Ray-map.bin")
        window.child_window(title="添加", control_type="Button").invoke()
        assert RangeFixture.waiting.wait(10)
        window.child_window(title="详情", control_type="Button").invoke()
        window.child_window(title="HTTP 分块 · 已完成 / 下载中 / 待下载", control_type="Text").wait("visible", timeout=10)
        window.child_window(title="20%", control_type="Text").wait("visible", timeout=5)
        window.capture_as_image().save(data / "light-chunk-map.png")
        dpi = resize_client(window, 840, 520)
        window.capture_as_image().save(data / "minimum-main.png")
        tools = show_tools(window)
        resize_client(tools, 840, 520)
        tools.capture_as_image().save(data / "minimum-tools.png")
        show_tasks(window)
        RangeFixture.release.set()
        window.child_window(title="完成", control_type="Text").wait("visible", timeout=20)
        window.close()
        assert process.wait(timeout=10) == 0
        print(f"PASS: tray, activation, light theme, live map, minimum windows ({dpi} DPI). Evidence: {data}", flush=True)
    finally:
        RangeFixture.release.set()
        server.shutdown()
        if process.poll() is None:
            process.terminate()
            process.wait(timeout=10)


if __name__ == "__main__":
    main()
