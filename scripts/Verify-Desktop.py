"""Real Windows UI acceptance. Requires Python packages pywinauto and Pillow.

Run from the repository root after dotnet build src/Ray.App.
All task data and screenshots stay under artifacts/acceptance.
"""
import hashlib
import base64
import json
import os
from pathlib import Path
import subprocess
import sqlite3
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from pywinauto.application import Application
from pywinauto import Desktop
from pyftpdlib.authorizers import DummyAuthorizer
from pyftpdlib.handlers import FTPHandler, ThrottledDTPHandler
from pyftpdlib.servers import FTPServer

ROOT = Path(__file__).resolve().parents[1]
EXECUTABLE = Path(os.environ.get("RAY_VERIFY_EXECUTABLE", ROOT / "src/Ray.App/bin/Debug/net8.0/Ray.App.exe"))
PAYLOAD = b"Ray desktop integrity fixture\n" * 4096
SLOW_PAYLOAD = bytes(range(256)) * 32768
SPLIT = threading.Event()


class Fixture(BaseHTTPRequestHandler):
    def do_GET(self):
        pages = {
            "/site/index": ('text/html', b'<html><head><title>Ray offline fixture</title><link rel="stylesheet" href="style.css"></head><body><h1>Ray offline fixture</h1><a href="child">child</a><a href="../report2.pdf">PDF</a><a href="../report2.pdf#again">duplicate</a><img src="asset.png"></body></html>'),
            "/site/child": ('text/html', b'<a href="index">loop</a><a href="../report2.pdf">duplicate</a>'),
            "/site/style.css": ('text/css', b'body { color: #123456; background-image: url(asset.png) }'),
            "/site/asset.png": ('image/png', base64.b64decode('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+aJd8AAAAASUVORK5CYII=')),
        }
        if self.path in pages:
            kind, body = pages[self.path]
            self.send_response(200)
            self.send_header("Content-Type", kind)
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            self.wfile.write(body)
            return
        payload = SLOW_PAYLOAD if self.path == "/slow.bin" else PAYLOAD
        start, end = 0, len(payload) - 1
        partial = self.headers.get("Range")
        if partial:
            first, last = partial.removeprefix("bytes=").split("-")
            start, end = int(first), int(last or end)
            if self.path == "/slow.bin" and 0 < start < 4194304:
                SPLIT.set()
        self.send_response(206 if partial else 200)
        self.send_header("ETag", '"desktop-fixture"')
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("Content-Length", str(end - start + 1))
        if partial:
            self.send_header("Content-Range", f"bytes {start}-{end}/{len(payload)}")
        self.end_headers()
        try:
            if self.path == "/slow.bin" and start == 0 and end > 0:
                self.wfile.write(payload[:1024])
                self.wfile.flush()
                if not SPLIT.wait(10):
                    raise AssertionError("idle connection never split the slow range")
                self.wfile.write(payload[1024 : end + 1])
            else:
                self.wfile.write(payload[start : end + 1])
        except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError):
            pass

    def log_message(self, *_):
        pass


def wait_for(predicate, seconds=15):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        if predicate():
            return
        time.sleep(0.1)
    raise AssertionError("Desktop acceptance timed out")


def click_id(window, name):
    control = window.child_window(auto_id=name, control_type="Button")
    control.wait("visible", timeout=10)
    control.invoke()


def show_tasks(window):
    click_id(window, "ViewAll")
    window.child_window(auto_id="DownloadUrl", control_type="Edit").wait("visible", timeout=10)


def show_tools(window):
    click_id(window, "NavTools")
    host = window.child_window(auto_id="DownloadToolTabs")
    host.wait("visible", timeout=10)
    assert not window.child_window(title="Ray 下载工具", control_type="Window").exists(timeout=0.2)
    return window


def toggle_control(window, name):
    control = window.child_window(auto_id=name)
    control.wait("visible", timeout=10)
    wrapper = control.wrapper_object()
    try:
        wrapper.toggle()
    except Exception:
        wrapper.invoke()


def set_control_value(control, value):
    if hasattr(control, "wait"):
        control.wait("visible", timeout=10)
    control.iface_value.SetValue(value)
    wait_for(lambda: control.iface_value.CurrentValue.replace("\r", "") == value.replace("\r", ""))


def set_value(window, name, value):
    control = window.child_window(auto_id=name, control_type="Edit")
    set_control_value(control, value)


def main():
    directory = ROOT / "artifacts" / "acceptance" / uuid.uuid4().hex
    directory.mkdir(parents=True)
    (directory / "settings.json").write_text(
        json.dumps({"SaveDirectory": str(directory / "downloads")}), encoding="utf-8"
    )
    server = ThreadingHTTPServer(("127.0.0.1", 0), Fixture)
    threading.Thread(target=server.serve_forever, daemon=True).start()
    ftp_root = directory / "ftp-source"
    ftp_root.mkdir()
    (ftp_root / "ftp.bin").write_bytes(SLOW_PAYLOAD)
    authorizer = DummyAuthorizer()
    authorizer.add_user("desktop", "desktop-test-pass", str(ftp_root), perm="elr")
    authorizer.add_anonymous(str(ftp_root), perm="elr")
    rest_offsets = []

    class SlowData(ThrottledDTPHandler):
        write_limit = 512 * 1024

    class FtpHandler(FTPHandler):
        dtp_handler = SlowData

        def ftp_REST(self, line):
            rest_offsets.append(int(line))
            return super().ftp_REST(line)

    FtpHandler.authorizer = authorizer
    ftp = FTPServer(("127.0.0.1", 0), FtpHandler)
    threading.Thread(target=lambda: ftp.serve_forever(timeout=0.1, handle_exit=False), daemon=True).start()
    env = {**os.environ, "RAY_DATA_DIRECTORY": str(directory)}
    process = subprocess.Popen(
        [str(EXECUTABLE)], env=env
    )
    try:
        app = Application(backend="uia").connect(process=process.pid, timeout=20)
        window = app.window(title="Ray")
        window.wait("visible", timeout=20)
        click_id(window, "ComposerOptions")
        click_id(window, "RequestOptions")
        def edit(name, text):
            set_value(window, name, text)
            time.sleep(0.1)
        edit("DownloadUrl", f"http://127.0.0.1:{server.server_port}/failed.bin")
        edit("ExpectedSha256", "0" * 64)
        window.child_window(title="添加", control_type="Button").invoke()
        wait_for(lambda: any("SHA-256 校验失败" in c.window_text()
                             for c in window.descendants(control_type="Text")))
        window.capture_as_image().save(str(directory / "sha256-failed.png"))
        edit("DownloadUrl", f"http://127.0.0.1:{server.server_port}/passed.bin")
        edit("ExpectedSha256", hashlib.sha256(PAYLOAD).hexdigest())
        window.child_window(title="添加", control_type="Button").invoke()
        output = directory / "downloads" / "passed.bin"
        wait_for(lambda: output.exists() and output.read_bytes() == PAYLOAD)
        wait_for(lambda: any("完成" in c.window_text()
                             for c in window.descendants(control_type="Text")))
        window.capture_as_image().save(str(directory / "sha256-passed.png"))
        expected_hash = window.child_window(auto_id="ExpectedSha256", control_type="Edit")
        wait_for(lambda: expected_hash.iface_value.CurrentValue == "")
        edit("DownloadUrl", f"http://127.0.0.1:{server.server_port}/slow.bin")
        window.child_window(title="添加", control_type="Button").invoke()
        output = directory / "downloads" / "slow.bin"
        wait_for(lambda: SPLIT.is_set() and output.exists() and output.read_bytes() == SLOW_PAYLOAD)
        window.capture_as_image().save(str(directory / "dynamic-split.png"))
        click_id(window, "NavCategories")
        classified = directory / "documents"
        names = [c for c in window.descendants(control_type="Edit") if c.element_info.automation_id == "CategoryName"]
        directories = [c for c in window.descendants(control_type="Edit") if c.element_info.automation_id == "CategoryDirectory"]
        document_index = next(index for index, control in enumerate(names) if control.iface_value.CurrentValue == "文档")
        set_control_value(directories[document_index], str(classified))
        window.child_window(title="保存分类规则", control_type="Button").invoke()
        show_tasks(window)
        edit("DownloadUrl", f"http://127.0.0.1:{server.server_port}/report.pdf")
        window.child_window(title="添加", control_type="Button").invoke()
        output = classified / "report.pdf"
        wait_for(lambda: output.exists() and output.read_bytes() == PAYLOAD)
        window.capture_as_image().save(str(directory / "classification.png"))
        once = directory / "once"
        edit("DownloadUrl", f"http://127.0.0.1:{server.server_port}/explicit.pdf")
        edit("SaveDirectory", str(once))
        edit("DownloadFileName", "my-document.pdf")
        window.child_window(title="添加", control_type="Button").invoke()
        output = once / "my-document.pdf"
        wait_for(lambda: output.exists() and output.read_bytes() == PAYLOAD)
        assert json.loads((directory / "settings.json").read_text(encoding="utf-8"))["SaveDirectory"] == str(directory / "downloads")
        edit("SaveDirectory", str(once))
        window.child_window(title="设为默认", control_type="Button").invoke()
        wait_for(lambda: json.loads((directory / "settings.json").read_text(encoding="utf-8"))["SaveDirectory"] == str(once))
        window.capture_as_image().save(str(directory / "save-options.png"))
        tools = show_tools(window)
        set_value(tools, "CrawlUrl", f"http://127.0.0.1:{server.server_port}/site/index")
        set_value(tools, "CrawlFilter", ".pdf")
        offline = directory / "offline"
        set_value(tools, "OfflineDirectory", str(offline))
        tools.child_window(title="开始抓取", control_type="Button").invoke()
        wait_for(lambda: any("发现 3 项" in c.window_text() for c in tools.descendants(control_type="Text")))
        tools.capture_as_image().save(str(directory / "crawler.png"))
        tools.child_window(title="勾选结果加入队列", control_type="Button").invoke()
        wait_for(lambda: any("已加入 1 个任务" in c.window_text() for c in tools.descendants(control_type="Text")))
        tools.child_window(title="打开离线页面", control_type="Button").invoke()
        wait_for(lambda: any("Ray offline fixture" in w.window_text() for w in Desktop(backend="uia").windows()), seconds=30)
        assert (offline / "index.html").exists()
        show_tasks(window)
        ftp_port = ftp.socket.getsockname()[1]
        edit("DownloadUrl", f"ftp://desktop:desktop-test-pass@127.0.0.1:{ftp_port}/ftp.bin")
        window.child_window(title="添加", control_type="Button").invoke()

        def ftp_state():
            with sqlite3.connect(directory / "ray.db") as database:
                return database.execute("select state,downloaded,save_path,url from tasks where protocol='ftp'").fetchone()

        wait_for(lambda: ftp_state() and ftp_state()[1] > 65536)
        window.child_window(title="暂停", control_type="Button").invoke()
        wait_for(lambda: ftp_state()[0] == "paused")
        assert "desktop-test-pass" not in ftp_state()[3]
        window.close()
        process.wait(timeout=10)
        process = subprocess.Popen([str(EXECUTABLE)], env=env)
        app = Application(backend="uia").connect(process=process.pid, timeout=20)
        window = app.window(title="Ray")
        window.wait("visible", timeout=30)
        # Two continue buttons exist: failed hash and paused FTP. Select FTP's card.
        ftp_label = window.child_window(title="ftp.bin", control_type="Text").wrapper_object()
        card = ftp_label.parent()
        while not any(c.window_text() == "继续" for c in card.descendants(control_type="Button")):
            card = card.parent()
        next(c for c in card.descendants(control_type="Button") if c.window_text() == "继续").invoke()
        wait_for(lambda: ftp_state()[0] == "completed", seconds=40)
        assert any(offset > 0 for offset in rest_offsets)
        assert Path(ftp_state()[2]).read_bytes() == SLOW_PAYLOAD
        window.capture_as_image().save(str(directory / "ftp-resumed.png"))
        print(f"PASS: desktop phase-one entries including FTP pause/restart/REST/content; artifacts: {directory}", flush=True)
    except Exception:
        try:
            window.capture_as_image().save(str(directory / "failure.png"))
            print(f"Desktop failure artifacts: {directory}", flush=True)
            print([(c.element_info.automation_id, c.window_text()) for c in window.descendants(control_type="Edit")], flush=True)
        except Exception:
            pass
        raise
    finally:
        try:
            app.window(title="Ray").close()
            process.wait(timeout=10)
        except Exception:
            process.terminate()
            process.wait(timeout=10)
        server.shutdown()
        ftp.close_all()


if __name__ == "__main__":
    main()
