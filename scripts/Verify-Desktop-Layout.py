"""Exact client-size screenshot matrix for the isolated Ray desktop shell."""
import ctypes

ctypes.windll.user32.SetProcessDpiAwarenessContext(ctypes.c_void_p(-4))

import json
import os
from pathlib import Path
import runpy
import subprocess
import threading
import time
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import win32api
import win32con
import win32gui
from PIL import ImageGrab
from pywinauto.application import Application

COMMON = runpy.run_path(str(Path(__file__).with_name("Verify-Desktop.py")))
ROOT = COMMON["ROOT"]
EXECUTABLE = COMMON["EXECUTABLE"]
click_id = COMMON["click_id"]
set_value = COMMON["set_value"]
set_control_value = COMMON["set_control_value"]
show_tasks = COMMON["show_tasks"]
show_tools = COMMON["show_tools"]
wait_for = COMMON["wait_for"]

PAYLOAD = bytes(range(256)) * 81920  # Five 4 MiB chunks.


class LayoutFixture(BaseHTTPRequestHandler):
    waiting = threading.Event()
    release = threading.Event()
    payload = PAYLOAD

    def do_GET(self):
        size = len(self.payload)
        first, last = 0, size - 1
        requested = self.headers.get("Range")
        if requested:
            first, last = (int(n) for n in requested.removeprefix("bytes=").split("-"))
        self.send_response(206 if requested else 200)
        self.send_header("Accept-Ranges", "bytes")
        self.send_header("ETag", '"ray-layout"')
        if requested:
            self.send_header("Content-Range", f"bytes {first}-{last}/{size}")
        self.send_header("Content-Length", str(last - first + 1))
        self.end_headers()
        if first > 0:
            self.waiting.set()
            self.release.wait(timeout=60)
        try:
            self.wfile.write(memoryview(self.payload)[first:last + 1])
        except (ConnectionAbortedError, ConnectionResetError, BrokenPipeError):
            pass

    def log_message(self, *_):
        pass


def client_geometry(hwnd):
    left, top = win32gui.ClientToScreen(hwnd, (0, 0))
    _, _, width, height = win32gui.GetClientRect(hwnd)
    return left, top, width, height


def resize(window, width, height):
    hwnd = window.wrapper_object().handle
    dpi = ctypes.windll.user32.GetDpiForWindow(hwnd)
    wanted = (round(width * dpi / 96), round(height * dpi / 96))
    for flags in (0, win32con.SWP_NOSENDCHANGING):
        left, top, right, bottom = win32gui.GetWindowRect(hwnd)
        client_left, client_top, old_width, old_height = client_geometry(hwnd)
        monitor = win32api.GetMonitorInfo(win32api.MonitorFromWindow(hwnd, win32con.MONITOR_DEFAULTTONEAREST))["Monitor"]
        win32gui.SetWindowPos(hwnd, 0, monitor[0] - (client_left - left), monitor[1] - (client_top - top),
                              wanted[0] + (right - left - old_width), wanted[1] + (bottom - top - old_height),
                              flags | win32con.SWP_NOZORDER | win32con.SWP_NOACTIVATE)
        time.sleep(0.35)
        if all(abs(actual - expected) <= 1 for actual, expected in zip(client_geometry(hwnd)[2:], wanted)):
            actual = client_geometry(hwnd)[2:]
            print(f"PASS resize {width}x{height} client={actual[0]}x{actual[1]} dpi={dpi} nosendchanging={bool(flags)}", flush=True)
            break
    actual = client_geometry(hwnd)[2:]
    assert all(abs(a - b) <= 1 for a, b in zip(actual, wanted)), (dpi, (width, height), wanted, actual)
    return dpi


def by_id(window, name, control_type=None):
    def matches():
        controls = window.descendants(control_type=control_type) if control_type else window.descendants()
        return [control for control in controls
                if control.element_info.automation_id == name and control.is_visible()]

    wait_for(lambda: bool(matches()), seconds=10)
    return sorted(matches(), key=lambda control: (control.rectangle().top, control.rectangle().left))[0]


def by_title(window, title, control_type):
    spec = window.child_window(title=title, control_type=control_type)
    spec.wait("visible", timeout=10)
    return spec.wrapper_object()


def visible_controls(window, auto_id):
    return [control for control in window.descendants()
            if control.element_info.automation_id == auto_id and control.is_visible()]


def exists_visible_id(window, name):
    try:
        matches = visible_controls(window, name)
        return bool(matches)
    except Exception:
        return False


def rect_tuple(control):
    rect = control.rectangle()
    return rect.left, rect.top, rect.right, rect.bottom


def is_inside(window, control, tolerance=2):
    x, y, width, height = client_geometry(window.wrapper_object().handle)
    left, top, right, bottom = rect_tuple(control)
    return (left >= x - tolerance and top >= y - tolerance and
            right <= x + width + tolerance and bottom <= y + height + tolerance)


def assert_inside(window, control):
    assert is_inside(window, control), (control.element_info.automation_id, rect_tuple(control), client_geometry(window.wrapper_object().handle))


def assert_within_viewport(control, viewport, tolerance=2):
    left, top, right, bottom = rect_tuple(control)
    v_left, v_top, v_right, v_bottom = rect_tuple(viewport)
    assert (v_left - tolerance <= left < right <= v_right + tolerance and
            v_top - tolerance <= top < bottom <= v_bottom + tolerance), (
        control.element_info.automation_id, rect_tuple(control), rect_tuple(viewport)
    )


def task_sort(window, expected):
    combo = by_id(window, "TaskSort", "ComboBox")
    wait_for(lambda: [child.window_text() for child in combo.descendants(control_type="Text")
                      if child.is_visible()] == [expected], seconds=5)
    return combo


def dismiss_banner(window):
    try:
        close = window.child_window(title="关闭提示", control_type="Button")
        if close.exists(timeout=0.2):
            close.invoke()
            time.sleep(0.15)
    except Exception:
        pass


def scroll_percent(window, name, percent):
    scroller = by_id(window, name)
    scroller.iface_scroll.SetScrollPercent(-1.0, float(percent))
    time.sleep(0.35)


def activate(window):
    hwnd = window.wrapper_object().handle
    try:
        win32gui.ShowWindow(hwnd, win32con.SW_RESTORE)
        win32gui.SetForegroundWindow(hwnd)
    except Exception:
        pass
    try:
        window.set_focus()
    except Exception:
        pass
    wait_for(lambda: win32gui.GetForegroundWindow() == hwnd, seconds=5)


def capture_client(window, path):
    hwnd = window.wrapper_object().handle
    activate(window)
    x, y, width, height = client_geometry(hwnd)
    monitor = win32api.GetMonitorInfo(win32api.MonitorFromWindow(hwnd, win32con.MONITOR_DEFAULTTONEAREST))["Monitor"]
    assert x >= monitor[0] and y >= monitor[1] and x + width <= monitor[2] and y + height <= monitor[3], (x, y, width, height, monitor)
    win32api.SetCursorPos((x + width // 2, y + max(8, height // 55)))
    time.sleep(0.2)
    image = ImageGrab.grab(bbox=(x, y, x + width, y + height), all_screens=True)
    assert image.size == (width, height), (image.size, width, height)
    image.save(path)
    return width, height


def capture_case(window, evidence, stem, dpi, checks=()):
    for control in checks:
        assert_inside(window, control)
    path = evidence / f"{stem}.png"
    width, height = capture_client(window, path)
    print(f"PASS layout {stem} client={width}x{height} dpi={dpi}", flush=True)


def has_keyboard_focus(control):
    return bool(control.element_info.element.CurrentHasKeyboardFocus)


def prove_ctrl_l(window):
    window.type_keys("^l", set_foreground=True)
    url = by_id(window, "DownloadUrl", "Edit")
    wait_for(lambda: has_keyboard_focus(url), seconds=5)


def click_button(window, title):
    by_title(window, title, "Button").invoke()


def wait_text(window, text):
    def matches():
        return [control for control in window.descendants(control_type="Text")
                if control.window_text() == text and control.is_visible()]

    wait_for(lambda: bool(matches()), seconds=10)
    return max(matches(), key=lambda control: control.rectangle().left)


def ensure_composer_open(window):
    if not exists_visible_id(window, "QueueSelector"):
        click_id(window, "ComposerOptions")


def ensure_composer_closed(window):
    if exists_visible_id(window, "QueueSelector"):
        click_id(window, "ComposerOptions")


def select_combo(window, combo, item):
    try:
        combo.select(item)
        time.sleep(0.25)
        return
    except Exception:
        pass
    try:
        combo.expand()
    except Exception:
        combo.click_input()
    time.sleep(0.3)

    def find_item():
        fallback = None
        for control in window.descendants():
            try:
                if control.window_text() != item or not control.is_visible():
                    continue
                if control.element_info.control_type == "ListItem":
                    return control
                fallback = control
            except Exception:
                pass
        return fallback

    wait_for(lambda: find_item() is not None, seconds=5)
    target = find_item()
    try:
        target.invoke()
    except Exception:
        target.click_input()
    time.sleep(0.25)


def make_case_fixture():
    return type("CaseLayoutFixture", (LayoutFixture,), {
        "waiting": threading.Event(),
        "release": threading.Event(),
    })


def run_case(theme, logical_size, keyboard_case, evidence):
    width, height = logical_size
    size_label = f"{width}x{height}"
    stem_prefix = f"{theme}-{size_label}"
    data = evidence / "data" / stem_prefix
    data.mkdir(parents=True)
    (data / "settings.json").write_text(
        json.dumps({"SaveDirectory": str(data / "downloads"), "ConnectionsPerTask": 2}), encoding="utf-8"
    )
    fixture_type = make_case_fixture()
    server = ThreadingHTTPServer(("127.0.0.1", 0), fixture_type)
    server.daemon_threads = True
    threading.Thread(target=server.serve_forever, daemon=True).start()
    env = {**os.environ, "RAY_DATA_DIRECTORY": str(data)}
    process = None
    window = None
    try:
        process = subprocess.Popen([str(EXECUTABLE)], env=env)
        app = Application(backend="uia").connect(process=process.pid, timeout=20)
        window = app.window(title="Ray")
        window.wait("visible", timeout=20)
        dpi = resize(window, width, height)

        click_id(window, "NavSettings")
        theme_combo = by_id(window, "ThemeMode", "ComboBox")
        select_combo(window, theme_combo, "浅色" if theme == "light" else "深色")
        click_button(window, "保存设置")
        wait_text(window, "设置已保存")
        dismiss_banner(window)
        show_tasks(window)

        empty_checks = [
            wait_text(window, "还没有下载任务"),
            by_id(window, "DownloadUrl", "Edit"),
            by_id(window, "TaskSearch", "Edit"),
            task_sort(window, "默认排序"),
            by_title(window, "导入种子", "Button"),
            by_id(window, "Minimize", "Button"),
            by_id(window, "Maximize", "Button"),
            by_id(window, "Close", "Button"),
        ]
        capture_case(window, evidence, f"{stem_prefix}-empty", dpi, empty_checks)

        ensure_composer_open(window)
        set_value(window, "DownloadUrl", "https://fixtures.example.test/queued-sample.bin")
        click_button(window, "仅添加")
        wait_text(window, "queued-sample.bin")
        dismiss_banner(window)
        click_id(window, "RequestOptions")

        advanced_viewport = by_id(window, "AdvancedOptions")
        task_viewport = by_id(window, "TaskWorkspace")
        task_viewport_rect = rect_tuple(task_viewport)
        task_search = by_id(window, "TaskSearch", "Edit")
        queued_text = wait_text(window, "queued-sample.bin")
        assert_within_viewport(task_search, task_viewport)
        assert_within_viewport(queued_text, task_viewport)
        advanced_left, advanced_top, advanced_right, advanced_bottom = rect_tuple(advanced_viewport)
        assert advanced_bottom - advanced_top <= round(340 * dpi / 96) + 2, (
            "AdvancedOptions height", advanced_bottom - advanced_top, round(340 * dpi / 96) + 2
        )
        assert advanced_bottom <= task_viewport.rectangle().top + 2, (
            "AdvancedOptions bottom", advanced_bottom, "TaskWorkspace top", task_viewport.rectangle().top
        )

        download_url = by_id(window, "DownloadUrl", "Edit")
        save_directory = by_id(window, "SaveDirectory", "Edit")
        download_file_name = by_id(window, "DownloadFileName", "Edit")
        queue_selector = by_id(window, "QueueSelector", "ComboBox")
        category_selector = by_id(window, "CategorySelector", "ComboBox")
        for control in [save_directory, download_file_name, queue_selector, category_selector]:
            assert_within_viewport(control, advanced_viewport)
        expected_hash = by_id(window, "ExpectedSha256", "Edit")
        if height == 740:
            assert_within_viewport(expected_hash, advanced_viewport)

        advanced_checks = [
            download_url,
            save_directory,
            download_file_name,
            queue_selector,
            category_selector,
            task_search,
            queued_text,
        ]
        capture_case(window, evidence, f"{stem_prefix}-advanced", dpi, advanced_checks)

        scroll_percent(window, "AdvancedOptions", 100)
        advanced_viewport = by_id(window, "AdvancedOptions")
        unchanged_task_viewport = by_id(window, "TaskWorkspace")
        assert rect_tuple(unchanged_task_viewport) == task_viewport_rect, (
            "TaskWorkspace viewport changed", rect_tuple(unchanged_task_viewport), task_viewport_rect
        )
        task_search = by_id(window, "TaskSearch", "Edit")
        queued_text = wait_text(window, "queued-sample.bin")
        assert_within_viewport(task_search, unchanged_task_viewport)
        assert_within_viewport(queued_text, unchanged_task_viewport)
        proxy = by_id(window, "RequestProxyPassword", "Edit")
        assert_within_viewport(proxy, advanced_viewport)
        if height == 520:
            capture_case(window, evidence, f"{stem_prefix}-advanced-scrolled", dpi, [proxy])
        scroll_percent(window, "AdvancedOptions", 0)

        if keyboard_case:
            url = by_id(window, "DownloadUrl", "Edit")
            url.set_focus()
            window.type_keys("{ESC}", set_foreground=True)
            wait_for(lambda: not exists_visible_id(window, "ExpectedSha256"), seconds=5)
            window.type_keys("{ESC}", set_foreground=True)
            wait_for(lambda: not exists_visible_id(window, "QueueSelector"), seconds=5)
        else:
            ensure_composer_closed(window)

        click_id(window, "NavSettings")
        settings_checks = [
            by_id(window, "ThemeMode", "ComboBox"),
            by_id(window, "ClipboardEnabled"),
            by_id(window, "CloseToTray"),
            by_title(window, "保存设置", "Button"),
        ]
        capture_case(window, evidence, f"{stem_prefix}-settings", dpi, settings_checks)
        if height == 520:
            scroll_percent(window, "SettingsContent", 100)
            quota_inputs = [by_id(window, "周期配额", "Edit"), by_id(window, "配额周期", "Edit")]
            settings_viewport = by_id(window, "SettingsContent")
            for quota_input in quota_inputs:
                assert_within_viewport(quota_input, settings_viewport)
            quota_checks = quota_inputs + [by_title(window, "保存设置", "Button")]
            capture_case(window, evidence, f"{stem_prefix}-settings-scrolled", dpi, quota_checks)
            scroll_percent(window, "SettingsContent", 0)
        if keyboard_case:
            prove_ctrl_l(window)

        click_id(window, "NavCategories")
        names = visible_controls(window, "CategoryName")
        extensions = visible_controls(window, "CategoryExtensions")
        directories = visible_controls(window, "CategoryDirectory")
        assert len(names) >= 3 and len(extensions) >= 3 and len(directories) >= 3
        for label, auto_id, inputs in [
            ("名称", "CategoryName", names),
            ("扩展名（逗号分隔）", "CategoryExtensions", extensions),
            ("保存目录（可留空）", "CategoryDirectory", directories),
        ]:
            label_left = wait_text(window, label).rectangle().left
            input_left = inputs[0].rectangle().left
            assert abs(label_left - input_left) <= 1, (label, label_left, input_left, auto_id)
        document_index = next(index for index, control in enumerate(names) if control.iface_value.CurrentValue == "文档")
        set_control_value(directories[document_index], r"C:\Downloads\文档")
        category_checks = [
            names[document_index],
            by_title(window, "+ 添加规则", "Button"),
            by_title(window, "保存分类规则", "Button"),
        ]
        capture_case(window, evidence, f"{stem_prefix}-categories", dpi, category_checks)

        tools = show_tools(window)
        tool_checks = [
            by_id(tools, "CrawlUrl", "Edit"),
            by_title(tools, "站点抓取", "TabItem"),
            by_title(tools, "ZIP 预览", "TabItem"),
            by_title(tools, "下载后扫描", "TabItem"),
            by_title(tools, "开始抓取", "Button"),
            by_title(tools, "取消抓取", "Button"),
            by_id(tools, "CrawlEmpty", "Text"),
        ]
        assert_within_viewport(by_id(tools, "CrawlEmpty", "Text"), by_id(tools, "CrawlContent"))
        capture_case(tools, evidence, f"{stem_prefix}-tools", dpi, tool_checks)
        if keyboard_case:
            prove_ctrl_l(tools)

        show_tasks(window)
        click_id(window, "NewQueue")
        set_value(window, "NewQueueName", "夜间下载")
        click_button(window, "创建队列")
        wait_text(window, "夜间下载")
        by_title(window, "启动队列", "Button")
        by_title(window, "定时计划", "Button")
        by_id(window, "TaskSort", "ComboBox")

        ensure_composer_open(window)
        queue_selector = by_id(window, "QueueSelector", "ComboBox")
        select_combo(window, queue_selector, "夜间下载")
        set_value(window, "DownloadUrl", "https://fixtures.example.test/Archive-2026.zip")
        click_button(window, "仅添加")
        wait_text(window, "Archive-2026.zip")
        ensure_composer_closed(window)
        click_button(window, "定时计划")
        set_value(window, "ScheduleStart", "2027-01-02 22:00")
        set_value(window, "ScheduleStop", "2027-01-03 07:00")
        set_value(window, "ScheduleInterval", "1440")
        task_sort(window, "队列顺序")
        queue_checks = [
            wait_text(window, "夜间下载"),
            by_id(window, "ScheduleStart", "Edit"),
            by_id(window, "ScheduleStop", "Edit"),
            by_id(window, "ScheduleInterval", "Edit"),
        ]
        dismiss_banner(window)
        capture_case(window, evidence, f"{stem_prefix}-queue", dpi, queue_checks)
        if height == 520:
            click_button(window, "定时计划")
            wait_for(lambda: not exists_visible_id(window, "ScheduleStart"), seconds=5)
            capture_case(window, evidence, f"{stem_prefix}-queue-collapsed", dpi,
                         [by_id(window, "TaskSearch", "Edit"), wait_text(window, "Archive-2026.zip")])

        ensure_composer_open(window)
        queue_selector = by_id(window, "QueueSelector", "ComboBox")
        select_combo(window, queue_selector, "默认队列")
        ensure_composer_closed(window)

        click_id(window, "ViewAll")
        active_url = f"http://127.0.0.1:{server.server_port}/active.bin"
        set_value(window, "DownloadUrl", active_url)
        if keyboard_case:
            url = by_id(window, "DownloadUrl", "Edit")
            url.set_focus()
            window.type_keys("{ENTER}", set_foreground=True)
        else:
            click_button(window, "添加")
        wait_for(lambda: fixture_type.waiting.is_set(), seconds=15)
        wait_text(window, "active.bin")
        task_sort(window, "默认排序")
        task_checks = [
            wait_text(window, "active.bin"),
            wait_text(window, "queued-sample.bin"),
            by_id(window, "TaskRun", "Button"),
            by_id(window, "TaskMore", "Button"),
        ]
        dismiss_banner(window)
        capture_case(window, evidence, f"{stem_prefix}-tasks", dpi, task_checks)
    except Exception:
        if window is not None:
            try:
                failure = evidence / f"{stem_prefix}-failure.png"
                capture_client(window, failure)
                print(f"Layout failure artifact: {failure}", flush=True)
            except Exception:
                pass
        raise
    finally:
        fixture_type.release.set()
        try:
            if window is not None:
                window.close()
            if process is not None:
                process.wait(timeout=10)
        except Exception:
            pass
        finally:
            if process is not None and process.poll() is None:
                process.terminate()
                process.wait(timeout=10)
            server.shutdown()
            server.server_close()


def main():
    evidence = ROOT / "artifacts" / "acceptance" / ("layout-" + uuid.uuid4().hex)
    evidence.mkdir(parents=True)
    cases = [
        ("dark", (1080, 740), True),
        ("dark", (840, 520), False),
        ("light", (1080, 740), False),
        ("light", (840, 520), False),
    ]
    for theme, size, keyboard_case in cases:
        run_case(theme, size, keyboard_case, evidence)
    print(f"PASS layout matrix: {evidence}", flush=True)


if __name__ == "__main__":
    main()
