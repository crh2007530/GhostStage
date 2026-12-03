import ctypes as c
from ctypes import wintypes as w
import os
from pathlib import Path
import shutil
import struct
import subprocess
import time
import uuid
import argparse
from contextlib import contextmanager
import json
import msvcrt
import winreg
from zipfile import ZipFile
from math import cos, hypot, pi, sin

from PIL import Image

user = c.WinDLL("user32", use_last_error=True)
kernel = c.WinDLL("kernel32", use_last_error=True)
gdi = c.WinDLL("gdi32", use_last_error=True)
ptr = c.c_void_p
user.CreateDesktopW.argtypes = [w.LPCWSTR, w.LPCWSTR, ptr, w.DWORD, w.DWORD, ptr]
user.CreateDesktopW.restype = ptr
user.GetThreadDesktop.restype = ptr
user.SetThreadDesktop.argtypes = [ptr]
user.CloseDesktop.argtypes = [ptr]
user.GetForegroundWindow.restype = w.HWND
user.SetThreadDpiAwarenessContext.argtypes = [ptr]
user.SetThreadDpiAwarenessContext.restype = ptr
kernel.CreateFileMappingW.argtypes = [ptr, ptr, w.DWORD, w.DWORD, w.DWORD, w.LPCWSTR]
kernel.CreateFileMappingW.restype = ptr
kernel.MapViewOfFile.argtypes = [ptr, w.DWORD, w.DWORD, w.DWORD, c.c_size_t]
kernel.MapViewOfFile.restype = ptr
kernel.UnmapViewOfFile.argtypes = [ptr]
kernel.CloseHandle.argtypes = [ptr]
gdi.CreateCompatibleDC.restype = ptr
gdi.CreateDIBSection.argtypes = [ptr, ptr, w.UINT, c.POINTER(ptr), ptr, w.DWORD]
gdi.CreateDIBSection.restype = ptr
gdi.SelectObject.argtypes = [ptr, ptr]
gdi.SelectObject.restype = ptr
gdi.DeleteObject.argtypes = [ptr]
gdi.DeleteDC.argtypes = [ptr]
user.PrintWindow.argtypes = [w.HWND, ptr, w.UINT]
user.SendMessageTimeoutW.argtypes = [w.HWND, w.UINT, w.WPARAM, w.LPARAM, w.UINT, w.UINT, c.POINTER(c.c_size_t)]
user.SendMessageTimeoutW.restype = w.LPARAM
user.PostMessageW.argtypes = [w.HWND, w.UINT, w.WPARAM, w.LPARAM]
callback_type = c.WINFUNCTYPE(w.BOOL, w.HWND, w.LPARAM)
cancel_file = None


def check_cancelled():
    if cancel_file and cancel_file.exists():
        raise RuntimeError("GhostStage cancelled the isolated Proteus workflow")


def require(ok, operation):
    if not ok:
        raise OSError(c.get_last_error(), operation)
    return ok


def windows(pid, root=None):
    found = []

    @callback_type
    def collect(hwnd, _):
        owner = w.DWORD()
        user.GetWindowThreadProcessId(hwnd, c.byref(owner))
        if owner.value == pid and user.IsWindowVisible(hwnd):
            caption = c.create_unicode_buffer(200)
            kind = c.create_unicode_buffer(100)
            user.GetWindowTextW(hwnd, caption, 200)
            user.GetClassNameW(hwnd, kind, 100)
            found.append((hwnd, kind.value, caption.value))
        return True

    if root:
        user.EnumChildWindows(root, collect, 0)
    else:
        user.EnumWindows(collect, 0)
    return found


def capture(hwnd, path):
    bounds = w.RECT()
    require(user.GetWindowRect(hwnd, c.byref(bounds)), "GetWindowRect")
    width, height = bounds.right - bounds.left, bounds.bottom - bounds.top
    dc = require(gdi.CreateCompatibleDC(None), "CreateCompatibleDC")
    bits = ptr()
    info = c.create_string_buffer(struct.pack("<IiiHHIIiiII", 40, width, -height, 1, 32, 0, 0, 0, 0, 0, 0))
    bitmap = require(gdi.CreateDIBSection(dc, c.byref(info), 0, c.byref(bits), None, 0), "CreateDIBSection")
    original = gdi.SelectObject(dc, bitmap)
    try:
        require(user.PrintWindow(hwnd, dc, 2), "PrintWindow")
        image = Image.frombytes("RGB", (width, height), c.string_at(bits, width * height * 4), "raw", "BGRX")
        image.save(path)
        return image
    finally:
        gdi.SelectObject(dc, original)
        gdi.DeleteObject(bitmap)
        gdi.DeleteDC(dc)


def send(hwnd, message, wp=0, lp=0):
    result = c.c_size_t()
    require(user.SendMessageTimeoutW(hwnd, message, wp, lp, 3, 1200, c.byref(result)), hex(message))
    return result.value


def point(x, y):
    return (x & 65535) | ((y & 65535) << 16)


def post(hwnd, message, wp=0, lp=0):
    check_cancelled()
    require(user.PostMessageW(hwnd, message, wp, lp), f"queue {message:#x}")


def wait_for(test, context, seconds=8):
    deadline = time.monotonic() + seconds
    while time.monotonic() < deadline:
        check_cancelled()
        result = test()
        if result:
            return result
        time.sleep(0.12)
    raise RuntimeError(f"Timed out waiting for {context}")


def project_data(path):
    with ZipFile(path) as project:
        return project.read("ROOT.DSN")


def owner(hwnd):
    pid = w.DWORD()
    user.GetWindowThreadProcessId(hwnd, c.byref(pid))
    return pid.value


def clipboard_free_text(hwnd, value):
    data = c.create_unicode_buffer(value)
    require(send(hwnd, 0x000C, 0, c.addressof(data)), "WM_SETTEXT")
    check = c.create_unicode_buffer(80)
    send(hwnd, 0x000D, len(check), c.addressof(check))
    if check.value != value:
        raise RuntimeError("Source property readback differs")


def receive_close(pid, root):
    handle = kernel.OpenProcess(0x101001, False, pid)
    if not handle:
        return
    try:
        if root and owner(root) == pid:
            user.PostMessageW(root, 0x0010, 0, 0)
        if kernel.WaitForSingleObject(handle, 1500) == 0x102:
            require(kernel.TerminateProcess(handle, 1), "stop the private Proteus process")
            kernel.WaitForSingleObject(handle, 1500)
    finally:
        kernel.CloseHandle(handle)


@contextmanager
def software_rendering():
    base = r"Software\Labcenter Electronics\Proteus 8 Professional"
    settings = [(base, "Default Graphics Mode"), (base + r"\ISIS\Settings", "Graphics Mode")]
    saved = []
    try:
        for path, key in settings:
            with winreg.OpenKey(winreg.HKEY_CURRENT_USER, path, 0, winreg.KEY_READ | winreg.KEY_SET_VALUE) as reg:
                try:
                    value = winreg.QueryValueEx(reg, key)
                except FileNotFoundError:
                    value = None
                saved.append((path, key, value))
                winreg.SetValueEx(reg, key, 0, winreg.REG_DWORD, 0)
        yield
    finally:
        for path, key, value in reversed(saved):
            with winreg.OpenKey(winreg.HKEY_CURRENT_USER, path, 0, winreg.KEY_SET_VALUE) as reg:
                if value is None:
                    winreg.DeleteValue(reg, key)
                else:
                    winreg.SetValueEx(reg, key, 0, value[1], value[0])


@contextmanager
def private_window(adapter, executable, project, expected_canvas):
    kernel.OpenProcess.restype = ptr
    kernel.WaitForSingleObject.argtypes = [ptr, w.DWORD]
    kernel.TerminateProcess.argtypes = [ptr, w.UINT]
    original = user.GetThreadDesktop(kernel.GetCurrentThreadId())
    nonce = uuid.uuid4().hex
    name = f"GhostStageProteus-{nonce}"
    mapping_name = f"Local\\GhostStageProteusCursor-{nonce}"
    desktop = require(user.CreateDesktopW(name, None, None, 0, 0xCF, None), "CreateDesktop")
    mapping = None
    view = None
    old_dpi = None
    pid = root = 0
    try:
        mapping = require(kernel.CreateFileMappingW(ptr(-1), None, 4, 0, 28, mapping_name), "CreateFileMapping")
        view = require(kernel.MapViewOfFile(mapping, 6, 0, 0, 28), "MapViewOfFile")
        state = (c.c_long * 7).from_address(view)
        launched = subprocess.run(
            [str(adapter / "rc-private-launch.exe"), f"WinSta0\\{name}", str(project), str(executable)],
            cwd=adapter, env={**os.environ, "GHOSTSTAGE_PROTEUS_CURSOR_MAP": mapping_name},
            creationflags=subprocess.CREATE_NO_WINDOW, text=True, capture_output=True, timeout=12,
        )
        if launched.returncode:
            raise RuntimeError(launched.stderr.strip() or "The private Proteus launcher failed")
        pid = int(launched.stdout.strip())
        require(user.SetThreadDesktop(desktop), "bind the worker thread to its private desktop")
        old_dpi = user.SetThreadDpiAwarenessContext(-2)
        root = wait_for(lambda: next((
            hwnd for hwnd, kind, title in windows(pid)
            if kind == "LX_APPLN_DClkNoDC" and project.stem in title
        ), None), "the private schematic window", 20)
        if not state[4]:
            raise RuntimeError("Proteus did not load its private cursor")
        require(user.SetWindowPos(root, None, 60, 60, 1730, 1112, 0x14), "position the private window")
        time.sleep(0.3)
        yield ProteusWindow(pid, root, state, expected_canvas)
    finally:
        try:
            if pid:
                receive_close(pid, root)
        finally:
            if old_dpi:
                user.SetThreadDpiAwarenessContext(old_dpi)
            user.SetThreadDesktop(original)
            if view:
                kernel.UnmapViewOfFile(view)
            if mapping:
                kernel.CloseHandle(mapping)
            user.CloseDesktop(desktop)


def client_size(hwnd):
    rect = w.RECT()
    require(user.GetClientRect(hwnd, c.byref(rect)), "client size")
    return rect.right, rect.bottom


class ProteusWindow:
    def __init__(self, pid, root, state, expected_canvas):
        self.pid, self.root, self.state = pid, root, state
        children = windows(pid, root)
        self.canvas = max((h for h, cls, _ in children if cls == "LX_APPLN_OwnDC"),
                          key=lambda h: client_size(h)[0] * client_size(h)[1])
        self.pane = next(h for h, cls, title in children if cls == "LX_APPLN_DClkNoDC")
        if tuple(expected_canvas) != client_size(self.canvas):
            raise RuntimeError(f"Unsupported Proteus canvas geometry {client_size(self.canvas)}")

    def command(self, number):
        post(self.root, 0x0111, number)

    def window(self, cls, title=None):
        return next((h for h, kind, caption in windows(self.pid)
                     if kind == cls and (title is None or title in caption)), None)

    def move(self, x, y):
        self.state[1], self.state[2] = x, y
        self.state[0] = self.canvas
        for target in (self.pane, self.canvas):
            post(target, 0x0020, self.canvas, point(1, 0x0200))
        post(self.canvas, 0x0200, 0, point(x, y))
        time.sleep(0.2)

    def click(self, target, x, y):
        post(target, 0x0201, 1, point(x, y))
        time.sleep(0.12)
        post(target, 0x0202, 0, point(x, y))

    def toolbar(self, x, y):
        user.ChildWindowFromPointEx.argtypes = [w.HWND, w.POINT, w.UINT]
        user.ChildWindowFromPointEx.restype = w.HWND
        bounds = w.RECT()
        require(user.GetWindowRect(self.root, c.byref(bounds)), "private root bounds")
        current = self.root
        while True:
            local = w.POINT(bounds.left + x, bounds.top + y)
            require(user.ScreenToClient(current, c.byref(local)), "toolbar coordinate")
            child = user.ChildWindowFromPointEx(current, local, 3)
            if not child or child == current:
                break
            current = child
        send(current, 0x0201, 1, point(local.x, local.y))
        send(current, 0x0202, 0, point(local.x, local.y))

    def _emit_live(self, target_hwnd=None):
        live_path = os.environ.get("GHOSTSTAGE_PROTEUS_LIVE_PNG")
        if not live_path:
            return
        try:
            tmp = Path(live_path + ".tmp.png")
            capture(target_hwnd or self.root, tmp)
            os.replace(tmp, live_path)
        except Exception:
            pass

    def choose_part(self, part):
        self.command(0xD0)
        picker = wait_for(lambda: self.window("QWidget", "Pick"), "device picker")
        field = next((h for h, _, name in windows(self.pid, picker) if name == "keywordsEdit"), None)
        if field is None:
            raise RuntimeError("Device picker has no recognized search field")
        self.click(picker, 58, 46)
        time.sleep(0.14)
        for char in part:
            post(picker, 0x0102, ord(char), 1)
        time.sleep(0.85)
        self._emit_live(picker)
        self.click(picker, 315, 76)
        time.sleep(0.22)
        post(picker, 0x0100, 0x0D)
        post(picker, 0x0101, 0x0D, 0xC0000001)
        wait_for(lambda: not user.IsWindowVisible(picker), "the committed part picker")
        self._emit_live(self.root)

    def select(self, count, expected):
        def find_selector():
            matches = [h for h, cls, _ in windows(self.pid, self.root)
                       if cls.upper() == "LISTBOX" and send(h, 0x018B) == count]
            return matches[0] if len(matches) == 1 else None
        selector = wait_for(find_selector, "the expected object selector")
        rows = []
        for index in range(count):
            value = c.create_unicode_buffer(160)
            send(selector, 0x0189, index, c.addressof(value))
            rows.append(value.value)
        if rows.count(expected) != 1:
            raise RuntimeError(f"Expected a unique {expected} selector row, got {rows}")
        index = rows.index(expected)
        height = send(selector, 0x01A1, 0)
        target = point(15, height * index + height // 2)
        send(selector, 0x0201, 1, target)
        send(selector, 0x0202, 0, target)
        if send(selector, 0x0188) != index:
            raise RuntimeError("Proteus did not select the requested row")

    def draw(self, step):
        if "picker" in step:
            self.choose_part(step["picker"])
        if "mode" in step:
            self.toolbar(*step["mode"])
        if "select" in step:
            self.select(step["rows"], step["select"])
        previous = self.state[3]
        for x, y in step["points"]:
            self.move(x, y)
            self.click(self.canvas, x, y)
            time.sleep(0.35)
            self._emit_live(self.root)
        if self.state[3] == previous:
            raise RuntimeError("No private cursor reads during the drawing step")
        post(self.canvas, 0x0100, 0x1B)
        post(self.canvas, 0x0101, 0x1B, 0xC0000001)
        time.sleep(0.45)
        self.command(0x0204)
        self._emit_live(self.root)

    def configure(self, frequency):
        self.move(643, 540)
        post(self.canvas, 0x0204, 2, point(643, 540))
        time.sleep(0.05)
        post(self.canvas, 0x0205, 0, point(643, 540))
        menu_window = wait_for(lambda: self.window("#32768"), "source context menu")
        menu = send(menu_window, 0x01E1)
        if user.GetMenuItemID(menu, 1) != 394:
            raise RuntimeError("Source context menu does not have the expected properties command")
        self.state[0] = menu_window
        self.state[1], self.state[2] = 55, 43
        send(menu_window, 0x0000)
        time.sleep(0.25)
        for message, buttons in ((0x0200, 0), (0x0201, 1), (0x0202, 0)):
            post(menu_window, message, buttons, point(55, 43))
            time.sleep(0.08)
        time.sleep(0.6)
        if not self.window("#32770", "编辑元件") and user.IsWindowVisible(menu_window):
            post(self.root, 0x001F)
            time.sleep(0.25)
            post(self.pane, 0x0111, 394)
        editor = wait_for(lambda: self.window("#32770", "编辑元件"), "source properties")
        fields = windows(self.pid, editor)
        for label, value in (("DC Offset:", "0"), ("Amplitude:", "0.5"), ("Frequency:", str(frequency))):
            index = next(i for i, (_, kind, title) in enumerate(fields) if kind == "Static" and title == label)
            control = next(h for h, kind, _ in fields[index + 1:] if kind == "Edit")
            clipboard_free_text(control, value)
        confirm = next(h for h, kind, title in fields if kind == "Button" and "(&O)" in title)
        post(confirm, 0x00F5)
        time.sleep(0.35)
        if user.IsWindowVisible(editor):
            post(editor, 0x0111, user.GetDlgCtrlID(confirm), confirm)
        wait_for(lambda: not user.IsWindowVisible(editor), "the committed source properties")
        self.command(0x0204)

    def simulate(self, destination):
        self.command(0x0240)
        scope = wait_for(lambda: self.window("QTool", "Digital Oscilloscope"), "interactive oscilloscope")
        time.sleep(2)
        image = capture(scope, destination)
        self._emit_live(scope)
        self.command(0x0246)
        return image


def waveform_measurements(image, expected_period):
    if image.size != (1384, 883):
        raise RuntimeError(f"Unexpected oscilloscope dimensions {image.size}")
    trace = []
    cyan = []
    for x in range(12, 806):
        pixels = [y for y in range(290, 347) if image.getpixel((x, y)) == (255, 245, 0)]
        if pixels:
            trace.append((x, sum(pixels) / len(pixels)))
        pixels = [y for y in range(380, 417) if image.getpixel((x, y)) in {(0, 147, 221), (0, 211, 221)}]
        if pixels:
            cyan.append((x, sum(pixels) / len(pixels)))
    values = [y for _, y in trace]
    if min(len(trace), len(cyan)) < 750 or max(values) - min(values) < 3:
        raise RuntimeError("Scope capture does not contain two varying traces")
    def fit(data, freq):
        mean = sum(y for _, y in data) / len(data)
        re = sum((y - mean) * cos(2 * pi * freq * x) for x, y in data)
        im = sum((y - mean) * sin(2 * pi * freq * x) for x, y in data)
        return 4 * hypot(re, im) / len(data) * 5 / 40
    freq = max((i / 10000 for i in range(200, 600)), key=lambda f: fit(trace, f))
    detected = 1 / freq
    if abs(detected - expected_period) > 1:
        raise RuntimeError(f"Signal period does not match expected {expected_period} pixels")
    vin, vout = fit(trace, freq), fit(cyan, freq)
    gain = vout / vin
    if not 0.8 <= vin <= 1.2 or not 0.42 <= gain <= 0.94:
        raise RuntimeError(f"Unexpected measured input {vin:.3f} Vpp or RC gain {gain:.3f}")
    return {"periodMs": round(detected / 40, 3), "inputVpp": round(vin, 3),
            "outputVpp": round(vout, 3), "gain": round(gain, 3)}


def run(args):
    global cancel_file
    cancel_file = Path(args.cancel) if args.cancel else None
    adapter = Path(__file__).resolve().parent
    executable = Path(args.proteus).resolve(strict=True)
    destination = Path(args.output).resolve()
    destination.mkdir(exist_ok=False)
    recipe = json.loads(Path(args.recipe or adapter / "recipe.json").read_text(encoding="utf-8"))
    receipt = {"completedSteps": [], "captures": 0, "measurements": {}, "reusedSchematic": bool(args.cached)}
    started = time.monotonic()
    original_foreground = user.GetForegroundWindow()
    original_pointer = w.POINT()
    require(user.GetCursorPos(c.byref(original_pointer)), "read the user's cursor position")
    lock_path = Path(os.environ["LOCALAPPDATA"]) / "GhostStage" / "proteus-runner.lock"
    lock_path.parent.mkdir(exist_ok=True)
    with lock_path.open("a+b") as lock:
        msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        if subprocess.run(["tasklist", "/FI", "IMAGENAME eq PDS.EXE", "/FO", "CSV", "/NH"],
                          capture_output=True, creationflags=subprocess.CREATE_NO_WINDOW).stdout.upper().startswith(b'"PDS.EXE"'):
            raise RuntimeError("An existing Proteus copy is open. The recipe only runs its own isolated instances.")
        with software_rendering():
            checkpoints = destination / "checkpoints"
            checkpoints.mkdir()
            previous = Path(args.cached) if args.cached else adapter / "Blank.pdsprj"
            for index, step in enumerate([] if args.cached else recipe["steps"], 1):
                project = checkpoints / f"{index:02d}-{step['id']}.pdsprj"
                shutil.copyfile(previous, project)
                before = project_data(project)
                with private_window(adapter, executable, project, recipe["canvasSize"]) as window:
                    window.draw(step)
                    after = wait_for(lambda: (data if (data := project_data(project)) != before else None),
                                     f"the saved {step['id']} project")
                if "placed" in step and after.count(step["placed"].encode()) < 3:
                    raise RuntimeError(f"The saved project has no verified {step['placed']} component instance")
                receipt["completedSteps"].append(step["id"])
                print(f"verified {step['id']}", flush=True)
                previous = project
            for hz in recipe["frequencies"]:
                label = f"{hz // 1000}kHz"
                project = destination / f"RC低通滤波_{label}.pdsprj"
                wave = destination / f"波形_{label}.png"
                shutil.copyfile(previous, project)
                with private_window(adapter, executable, project, recipe["canvasSize"]) as window:
                    window.configure(hz)
                    wait_for(lambda: f"{{FREQ={hz}}}".encode() in project_data(project)
                             and b"{VA=0.5}" in project_data(project), "saved source frequency and amplitude")
                    measurements = waveform_measurements(window.simulate(wave), round(40000 / hz))
                receipt["completedSteps"].append(f"simulation-{label}")
                receipt["captures"] += 1
                receipt["measurements"][label] = measurements
                print(f"verified {label}: {measurements}", flush=True)
            if receipt["measurements"]["1kHz"]["gain"] <= receipt["measurements"]["2kHz"]["gain"]:
                raise RuntimeError("Measured gain did not decrease at 2 kHz")
            if not args.cached:
                shutil.copyfile(previous, destination / "verified-schematic.pdsprj")
    final_pointer = w.POINT()
    require(user.GetCursorPos(c.byref(final_pointer)), "read the user's final cursor position")
    receipt["sameForegroundAtEnd"] = user.GetForegroundWindow() == original_foreground
    receipt["samePhysicalPointerAtEnd"] = (final_pointer.x, final_pointer.y) == (original_pointer.x, original_pointer.y)
    receipt["seconds"] = round(time.monotonic() - started, 1)
    (destination / "验收.json").write_text(json.dumps(receipt, ensure_ascii=False, indent=2), encoding="utf-8")
    print(json.dumps(receipt, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--proteus", required=True)
    parser.add_argument("--output", required=True)
    parser.add_argument("--recipe")
    parser.add_argument("--cancel")
    parser.add_argument("--cached")
    run(parser.parse_args())
