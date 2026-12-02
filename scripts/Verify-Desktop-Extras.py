"""Real Windows acceptance for phase two, with isolated Ray data."""
import json
import io
import os
from pathlib import Path
import runpy
import sqlite3
import subprocess
import threading
import time
import uuid
import zipfile
from http.server import ThreadingHTTPServer

from pywinauto.application import Application
import win32clipboard

COMMON = runpy.run_path(str(Path(__file__).with_name("Verify-Desktop.py")))
ROOT, PAYLOAD = COMMON["ROOT"], COMMON["PAYLOAD"]
EXECUTABLE = COMMON["EXECUTABLE"]
wait_for = COMMON["wait_for"]
RELEASE_MANUAL = threading.Event()
ZIP_STREAM = io.BytesIO()
with zipfile.ZipFile(ZIP_STREAM, "w", compression=zipfile.ZIP_STORED) as archive:
    archive.writestr("folder/readme.txt", b"Ray ZIP fixture\n" * 20000)
ZIP_PAYLOAD = ZIP_STREAM.getvalue()
ZIP_RANGES = []


class ExtraFixture(COMMON["Fixture"]):
    def do_GET(self):
        if self.path == "/sample.zip":
            first, last = 0, len(ZIP_PAYLOAD) - 1
            requested = self.headers.get("Range")
            if requested:
                start, end = requested.removeprefix("bytes=").split("-")
                first, last = int(start), int(end or last)
            ZIP_RANGES.append(last - first + 1)
            self.send_response(206 if requested else 200)
            self.send_header("Content-Type", "application/zip")
            self.send_header("ETag", '"zip-fixture"')
            self.send_header("Content-Length", str(last - first + 1))
            if requested:
                self.send_header("Content-Range", f"bytes {first}-{last}/{len(ZIP_PAYLOAD)}")
            self.end_headers()
            self.wfile.write(ZIP_PAYLOAD[first:last + 1])
            return
        if self.path == "/manual.bin":
            self.send_response(200)
            self.send_header("Content-Length", str(len(PAYLOAD)))
            self.end_headers()
            RELEASE_MANUAL.wait(60)
            return
        super().do_GET()


def clipboard_text():
    win32clipboard.OpenClipboard()
    try:
        if win32clipboard.IsClipboardFormatAvailable(win32clipboard.CF_UNICODETEXT):
            return win32clipboard.GetClipboardData(win32clipboard.CF_UNICODETEXT)
        return None
    finally:
        win32clipboard.CloseClipboard()


def set_clipboard(text):
    win32clipboard.OpenClipboard()
    try:
        win32clipboard.EmptyClipboard()
        win32clipboard.SetClipboardText(text, win32clipboard.CF_UNICODETEXT)
    finally:
        win32clipboard.CloseClipboard()


def main():
    directory = ROOT / "artifacts" / "acceptance" / ("extras-" + uuid.uuid4().hex)
    directory.mkdir(parents=True)
    (directory / "settings.json").write_text(json.dumps({"SaveDirectory": str(directory / "downloads")}), encoding="utf-8")
    server = ThreadingHTTPServer(("127.0.0.1", 0), ExtraFixture)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    env = {**os.environ, "RAY_DATA_DIRECTORY": str(directory)}
    process = subprocess.Popen([str(EXECUTABLE)], env=env)
    previous_clipboard = clipboard_text()
    fixture_clipboards = set()
    try:
        app = Application(backend="uia").connect(process=process.pid, timeout=20)
        window = app.window(title="Ray")
        window.wait("visible", timeout=30)
        url = window.child_window(auto_id="DownloadUrl", control_type="Edit")
        window.child_window(title="设置", control_type="Button").invoke()
        enabled = window.child_window(title="自动监测 Windows 剪贴板下载链接", control_type="CheckBox")
        enabled.toggle()
        first = f"http://127.0.0.1:{server.server_port}/clipboard.bin"
        fixture_clipboards.add(first)
        set_clipboard(first)
        wait_for(lambda: url.iface_value.CurrentValue == first)
        url.iface_value.SetValue("")
        set_clipboard(first)
        time.sleep(0.4)
        assert url.iface_value.CurrentValue == ""
        multiline = f"{first}\nftp://127.0.0.1/example.bin"
        fixture_clipboards.add(multiline)
        set_clipboard(multiline)
        wait_for(lambda: url.iface_value.CurrentValue.replace("\r", "") == multiline)
        url.iface_value.SetValue(first)
        window.child_window(title="添加", control_type="Button").invoke()
        output = directory / "downloads" / "clipboard.bin"
        wait_for(lambda: output.exists() and output.read_bytes() == PAYLOAD)
        window.child_window(title="复制链接", control_type="Button").invoke()
        time.sleep(0.4)
        assert url.iface_value.CurrentValue == ""
        enabled.toggle()
        disabled_url = first + "?disabled"
        fixture_clipboards.add(disabled_url)
        set_clipboard(disabled_url)
        time.sleep(0.4)
        assert url.iface_value.CurrentValue == ""
        window.capture_as_image().save(str(directory / "clipboard.png"))
        url.iface_value.SetValue(f"http://127.0.0.1:{server.server_port}/manual.bin")
        window.child_window(title="添加", control_type="Button").invoke()

        def task_state(name):
            with sqlite3.connect(directory / "ray.db") as database:
                return database.execute("select state,error from tasks where file_name=?", (name,)).fetchone()

        wait_for(lambda: task_state("manual.bin") and task_state("manual.bin")[0] == "running")
        window.child_window(title="暂停", control_type="Button").invoke()
        wait_for(lambda: task_state("manual.bin")[0] == "paused")
        window.child_window(auto_id="周期配额", control_type="Edit").iface_value.SetValue("0.0625")
        window.child_window(auto_id="配额周期", control_type="Edit").iface_value.SetValue("0.5")
        window.child_window(title="保存配额", control_type="Button").invoke()
        url.iface_value.SetValue(f"http://127.0.0.1:{server.server_port}/quota.bin")
        window.child_window(title="添加", control_type="Button").invoke()
        wait_for(lambda: task_state("quota.bin") and task_state("quota.bin")[0] == "paused")
        assert "配额" in task_state("quota.bin")[1]
        window.capture_as_image().save(str(directory / "quota-paused.png"))
        window.close()
        process.wait(timeout=10)
        with sqlite3.connect(directory / "ray.db") as database:
            saved_quota = json.loads(database.execute("select value from preferences where key='traffic.quota'").fetchone()[0])
            assert saved_quota["UsedBytes"] >= 65536
        process = subprocess.Popen([str(EXECUTABLE)], env=env)
        app = Application(backend="uia").connect(process=process.pid, timeout=20)
        window = app.window(title="Ray")
        window.wait("visible", timeout=30)
        wait_for(lambda: task_state("quota.bin")[0] == "completed", seconds=45)
        assert task_state("manual.bin")[0] == "paused"
        assert (directory / "downloads/quota.bin").read_bytes() == PAYLOAD
        window.capture_as_image().save(str(directory / "quota-renewed.png"))
        window.child_window(title="设置", control_type="Button").invoke()
        window.child_window(auto_id="周期配额", control_type="Edit").iface_value.SetValue("")
        window.child_window(title="保存配额", control_type="Button").invoke()
        window.child_window(title="设置", control_type="Button").invoke()
        window.child_window(title="下载工具", control_type="Button").invoke()
        tools = window.child_window(title="Ray 下载工具", control_type="Window")
        tools.wait("visible", timeout=20)
        tools.child_window(title="ZIP 预览", control_type="TabItem").select()
        zip_source = tools.child_window(auto_id="ZipSource", control_type="Edit")
        zip_source.iface_value.SetValue(f"http://127.0.0.1:{server.server_port}/sample.zip")
        tools.child_window(title="预览 ZIP", control_type="Button").invoke()
        wait_for(lambda: any("folder/readme.txt" in c.window_text() for c in tools.descendants()))
        assert sum(ZIP_RANGES) < 70000
        tools.capture_as_image().save(str(directory / "zip-remote.png"))
        local_zip = directory / "本地 预览.zip"
        local_zip.write_bytes(ZIP_PAYLOAD)
        zip_source.iface_value.SetValue(str(local_zip))
        tools.child_window(title="预览 ZIP", control_type="Button").invoke()
        wait_for(lambda: any("共 1 项" in c.window_text() for c in tools.descendants(control_type="Text")))
        broken = directory / "broken.zip"
        broken.write_bytes(b"bad")
        zip_source.iface_value.SetValue(str(broken))
        tools.child_window(title="预览 ZIP", control_type="Button").invoke()
        wait_for(lambda: any("缺少目录结束记录" in c.window_text() for c in tools.descendants(control_type="Text")))
        tools.capture_as_image().save(str(directory / "zip-invalid.png"))
        tools.close()
        for mode, expected, label in [("clean", "passed", "扫描通过"), ("threat", "threat", "发现威胁"), ("error", "failed", "扫描器执行失败")]:
            window.child_window(title="下载工具", control_type="Button").invoke()
            tools = window.child_window(title="Ray 下载工具", control_type="Window")
            tools.wait("visible", timeout=20)
            tools.child_window(title="下载后扫描", control_type="TabItem").select()
            checkbox = tools.child_window(title="下载完成后调用本地扫描器", control_type="CheckBox")
            if checkbox.get_toggle_state() == 0:
                checkbox.toggle()
            executable = Path(os.environ["SystemRoot"]) / "System32/WindowsPowerShell/v1.0/powershell.exe"
            tools.child_window(auto_id="ScannerExecutable", control_type="Edit").iface_value.SetValue(str(executable))
            arguments = ["-NoProfile", "-NonInteractive", "-File", str(ROOT / "scripts/mock-scanner.ps1"), "{file}", mode]
            tools.child_window(auto_id="ScannerArguments", control_type="Edit").iface_value.SetValue("\n".join(arguments))
            tools.child_window(title="保存扫描器设置", control_type="Button").invoke()
            wait_for(lambda: any("扫描器设置已保存" in c.window_text() for c in tools.descendants(control_type="Text")))
            tools.close()
            name = f"scan-{mode}.bin"
            window.child_window(auto_id="DownloadUrl", control_type="Edit").iface_value.SetValue(f"http://127.0.0.1:{server.server_port}/{name}")
            window.child_window(title="添加", control_type="Button").invoke()
            wait_for(lambda: task_state(name) and task_state(name)[0] in ("completed", "failed"), seconds=30)
            with sqlite3.connect(directory / "ray.db") as database:
                result = json.loads(database.execute("select result from task_scans join tasks on tasks.id=task_scans.task_id where file_name=?", (name,)).fetchone()[0])
                assert result["Status"] == expected
            wait_for(lambda: any(label in c.window_text() for c in window.descendants(control_type="Text")))
            for control in window.descendants():
                try:
                    if control.iface_scroll.CurrentVerticallyScrollable:
                        control.iface_scroll.SetScrollPercent(-1.0, 0.0)
                except Exception:
                    pass
            window.capture_as_image().save(str(directory / f"scanner-{mode}.png"))
        print(f"PASS: all phase-two desktop entries, including scanner clean/threat/error; artifacts: {directory}", flush=True)
    except Exception:
        try:
            window.capture_as_image().save(str(directory / "failure.png"))
            print(f"Failure artifacts: {directory}", flush=True)
        except Exception:
            pass
        raise
    finally:
        try:
            window.close()
            process.wait(timeout=10)
        except Exception:
            process.terminate()
            process.wait(timeout=10)
        if clipboard_text() in fixture_clipboards and previous_clipboard is not None:
            set_clipboard(previous_clipboard)
        RELEASE_MANUAL.set()
        server.shutdown()


if __name__ == "__main__":
    main()
