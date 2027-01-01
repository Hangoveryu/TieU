"""Run via python -B -X utf8 tools/windows-lab/phone.py --isolated-avd.
Requires OpenCV and an empty, disposable TieUClipboardLab emulator with the Android APK.
No real phone, external network, interactive clipboard or persistent QR code is used.
"""
import argparse
import base64
from pathlib import Path
import re
import subprocess
import time
from xml.etree import ElementTree as ET
import station

APP = "dev.tieu.mobile"
SERIAL = "emulator-5586"
COMPONENT = APP + "/.MainActivity"
READER = APP + ":reader"
MANAGER = "shizuku_server"


def adb(*args):
    return subprocess.check_output(["adb", "-s", SERIAL, *args], timeout=18,
                                   encoding="utf-8", errors="replace").strip()


def shell(cmd):
    return adb("shell", cmd)


def preflight():
    if (adb("emu", "avd", "name").splitlines()[0] != "TieUClipboardLab"
            or shell("getprop ro.kernel.qemu") != "1"):
        raise RuntimeError("Requires the isolated emulator")


def tree():
    # Android can report a null accessibility root while a permission sheet animates.
    for _ in range(3):
        raw = adb("exec-out", "uiautomator", "dump", "/dev/tty")
        start = raw.find("<?xml")
        end = raw.find("</hierarchy>")
        if start >= 0 and end >= 0:
            return ET.fromstring(raw[start:end + 12])
        time.sleep(.6)
    raise RuntimeError("No visible UI")


def exists(*texts):
    labels = [n.get("text", "") for n in tree().iter("node") if n.get("package") == APP]
    return all(any(text in label for label in labels) for text in texts)


def control(label, package=None):
    package = package or APP
    for _ in range(3):
        nodes = [n for n in tree().iter("node") if n.get("package") == package and
                 (label in (n.get("text"), n.get("content-desc")) or
                  (label == "input" and n.get("class") == "android.widget.EditText"))
                 and n.get("enabled") == "true"]
        if len(nodes) == 1:
            x, y, r, b = map(int, re.findall(r"\d+", nodes[0].attrib["bounds"]))
            return (x+r)//2, (y+b)//2
        time.sleep(.55)
    raise RuntimeError("No unique control: " + label)


def tap(label, package=None):
    x, y = control(label, package)
    shell(f"input tap {x} {y}")
    time.sleep(.45)


def sheet_action(title, action, checks=(), *, checked=None):
    """Inspect only the expected dialog, including its scrolled content, before tapping."""
    remaining = list(checks)
    for _ in range(6):
        # Both the settings and diagnostics dialogs have a Done button. Re-read
        # the active window on each step and never reuse pre-scroll coordinates.
        nodes = [n for n in tree().iter("node") if n.get("package") == APP]
        if not any(n.get("text") == title and n.get("class") == "android.widget.TextView"
                   for n in nodes):
            raise RuntimeError("Expected dialog: " + title)
        labels = "\n".join(n.get("text", "") for n in nodes)
        if title == "运行统计" and any(t in labels for t in ("Phone-", "Desktop-", "tieu://pair/")):
            raise RuntimeError("Unexpected clipboard sample or invitation in diagnostics")
        remaining = [pattern for pattern in remaining if not re.search(pattern, labels)]
        buttons = [n for n in nodes if n.get("text") == action and n.get("enabled") == "true"
                   and n.get("clickable") == "true"]
        if not remaining and len(buttons) == 1:
            if checked is not None and (buttons[0].get("checkable") != "true"
                                        or buttons[0].get("checked") != str(checked).lower()):
                raise RuntimeError("Unexpected switch state: " + action)
            left, top, right, bottom = map(int, re.findall(r"\d+", buttons[0].attrib["bounds"]))
            shell(f"input tap {(left + right) // 2} {(top + bottom) // 2}")
            time.sleep(.55)
            return
        scrolls = [n for n in nodes if n.get("class") == "android.widget.ScrollView"
                   and n.get("scrollable") == "true"]
        if len(scrolls) != 1:
            break
        left, top, right, bottom = map(int, re.findall(r"\d+", scrolls[0].attrib["bounds"]))
        x = (left + right) // 2
        inset = (bottom - top) // 5
        shell(f"input swipe {x} {bottom - inset} {x} {top + inset} 450")
        time.sleep(.5)
    if remaining:
        raise RuntimeError("Dialog check not met: " + remaining[0])
    raise RuntimeError("No unique dialog action: " + action)


def until(test, label, timeout=20):
    start = time.monotonic()
    while time.monotonic() - start < timeout:
        if test():
            return
        time.sleep(.55)
    raise RuntimeError(label)


def sample(name, send):
    if name not in ("Phone-before", "Phone-now", "Phone-later", "Phone-auto"):
        raise RuntimeError("Use synthetic data")
    tap("input")
    shell("input text " + name)
    shell("input keycombination 113 29; input keycombination 113 31")
    time.sleep(.5)
    # A hardware-keyboard AVD may have no visible IME. Back would then
    # leave the app instead of dismissing the keyboard.
    if "mInputShown=true" in shell("dumpsys input_method"):
        shell("input keyevent KEYCODE_BACK")
        time.sleep(.4)
    tap("清除搜索")
    if send:
        tap(send)
    until(lambda: exists(name), "local history missing " + name)


def upgrade_companion():
    """Migrate a disposable earlier pairing with one pending offline row."""
    station.verify()
    preflight()

    def require_version(*versions):
        info = shell("dumpsys package " + APP)
        for version in versions:
            if "versionName=" + version + "-preview" in info:
                return version
        raise RuntimeError("Expected a matching preview version on the lab emulator")

    gradle = (station.root / "mobile/build.gradle").read_text(encoding="utf-8")
    target, = re.findall(r"^\s*versionName\s*=\s*['\"](\d+\.\d+\.\d+)-preview['\"]", gradle, re.M)
    prior = require_version("0.1.2", "0.1.3", "0.1.4", "0.1.5", "0.1.7", "0.1.8", "0.1.9", "0.1.10")
    if prior == target:
        raise RuntimeError("Upgrade requires an earlier preview")
    build = Path("out/mobile/TieU-Android.apk").resolve(strict=True)
    if "Success" not in adb("install", "-r", str(build)):
        raise RuntimeError("In-place preview upgrade failed")
    require_version(target)
    print("Updated isolated preview from", prior, "to", target, flush=True)


def browser_copy(window):
    """Synthetic Chromium formats. Never inspect or restore the interactive clipboard."""
    import win32clipboard as cb
    station.verify()
    cb.OpenClipboard(window)
    try:
        cb.EmptyClipboard()
        cb.SetClipboardData(cb.RegisterClipboardFormat("HTML Format"), b"<b>Sample</b>\0")
        cb.SetClipboardText("浏览器合成文字", cb.CF_UNICODETEXT)
        for name in ("Chromium Web Custom MIME Data Format", "Chromium internal source RFH token",
                     "Chromium internal source URL"):
            cb.SetClipboardData(cb.RegisterClipboardFormat(name), bytes(4))
    finally:
        cb.CloseClipboard()


def desktop():
    import win32event
    import win32gui
    import win32process
    station.verify()
    report = station.lab / (station.station_name() + ".log")
    binary = Path("tests/TieU.Desktop.Tests/bin/Release/net48/TieU.Desktop.Tests.exe").resolve()
    _, task = station.start([binary, "--idle-check" if options.idle_check else "--sync-check"])
    request = report.with_suffix(".web-request")
    after_wake = report.with_suffix(".web-resume")
    resumed = False
    window = None
    try:
        deadline = time.monotonic() + (165 if options.idle_check else 45)
        while win32event.WaitForSingleObject(task, 10) == win32event.WAIT_TIMEOUT:
            if time.monotonic() > deadline:
                raise TimeoutError("LAN checks timed out")
            win32gui.PumpWaitingMessages()
            if window is None and request.exists():
                window = win32gui.CreateWindow("STATIC", "TieU sample", 0, 0, 0, 0, 0, 0, 0, 0, None)
                browser_copy(window)
            if window is not None and not resumed and after_wake.exists():
                resumed = True
                browser_copy(window)
        if win32process.GetExitCodeProcess(task):
            raise RuntimeError("LAN checks failed")
    finally:
        if window is not None:
            win32gui.DestroyWindow(window)
        task.Close()
        if report.is_file():
            print(report.read_text("utf-8")[:1900])


def process_id(name):
    if name not in (APP, READER, MANAGER):
        raise ValueError("Unknown test process")
    pid = shell(f"pidof {name} || true")
    if pid and not re.fullmatch(r"[1-9][0-9]+", pid):
        raise RuntimeError("Ambiguous process identity: " + name)
    return pid


def service(name, expected=None):
    """Capture an exact shell process identity or terminate that same instance on the lab AVD."""
    station.verify()
    preflight()
    if name not in (READER, MANAGER):
        raise ValueError("Unexpected service")
    pid = process_id(name)
    if not pid:
        raise RuntimeError("Missing test process: " + name)
    proc = "/proc/" + pid
    # Check numeric UID, argv[0] and start ticks again immediately before TERM. Never
    # signal a PID obtained from a previous device or an unrelated replacement process.
    checks = (
        'test "$(getprop ro.kernel.qemu)" = 1',
        'test "$(id -u)" = 2000',
        f'test "$(pidof {name})" = {pid}',
        f"grep -Eq '^Uid:([[:space:]]+2000){{4}}$' {proc}/status",
        f"""test "$(tr '\\000' '\\n' < {proc}/cmdline | head -n 1)" = {name}""",
        f"ticks=$(cut -d ' ' -f 22 {proc}/stat)",
    )
    if expected is None:
        ticks = shell(" && ".join((*checks, 'echo "$ticks"')))
        if not re.fullmatch("[0-9]+", ticks):
            raise RuntimeError("Cannot verify service start time")
        return pid, ticks
    if pid != expected[0] or not re.fullmatch("[0-9]+", expected[1]):
        raise RuntimeError("Test process changed")
    shell(" && ".join((*checks, f'test "$ticks" = {expected[1]}', f"kill -TERM {pid}")))


def require_absent(seconds, *names):
    until_time = time.monotonic() + seconds
    while True:
        if any(process_id(name) for name in names):
            raise RuntimeError("Unexpected restart of " + ", ".join(names))
        if time.monotonic() >= until_time:
            return
        time.sleep(.4)


def focused():
    return [n.get("text") for n in tree().iter("node")
            if n.get("package") == "com.google.android.settings.intelligence"
            and n.get("class") == "android.widget.EditText" and n.get("focused") == "true"]


def settings_search():
    # The disposable AVD may restore the previous run's Settings search.
    shell("am start -W -f 0x10008000 -a android.settings.SETTINGS")
    tap("Search Settings", "com.android.settings")
    until(focused, "Settings search not available")


def copy_from_settings(name):
    if name not in ("Phone-recovered", "Phone-paused", "Phone-resumed", "Phone-manual",
                    "Phone-unlocked", "Phone-cleared", "Phone-newer") or not focused():
        raise RuntimeError("Expected synthetic Settings input")
    shell(f"input keycombination 113 29; input keyevent 67; input text {name}; "
          "input keycombination 113 29; input keycombination 113 31")
    if name == "Phone-paused":
        # A missing desktop sample only counts if Ctrl+C actually worked.
        shell("input keycombination 113 29; input keyevent 67; input keycombination 113 50")
        until(lambda: focused() == [name], "paused control copy not available locally")


def recover_reader(command):
    original = service(READER)
    started = time.monotonic()
    service(READER, original)
    until(lambda: process_id(READER) not in ("", original[0]), "reader not relaunched", 25)
    elapsed = time.monotonic() - started
    # Registration follows process creation. Do not bring TieU to the foreground
    # or re-copy on failure: the new reader must deliver this one event unaided.
    time.sleep(2)
    copy_from_settings("Phone-recovered")
    until(lambda: "Phone-recovered" in command("stats"), "background copy after restart missing")
    print(f"New reader PID observed after {elapsed:.2f}s; background copy delivered", flush=True)


def notification(label, *, connected=True):
    preflight()
    # Only inspect the synthetic emulator and do not print any notification.
    state = "已连接电脑" if connected else "等待电脑连接"
    status = shell(f"dumpsys notification --noredact | grep -F 'android.text=String ({state}' || true")
    return label in status


def asleep_check(command):
    original = service(READER)
    shell("input keyevent KEYCODE_SLEEP")
    try:
        until(lambda: "mWakefulness=Asleep" in shell("dumpsys power"), "screen did not sleep")
        service(READER, original)
        until(lambda: not process_id(READER), "reader did not exit during sleep")
        require_absent(5, READER)
    finally:
        shell("input keyevent KEYCODE_WAKEUP; wm dismiss-keyguard")
    started = time.monotonic()
    until(lambda: process_id(READER) not in ("", original[0]) and notification("自动读取中"),
          "no background recovery after wake", 15)
    elapsed = time.monotonic() - started
    copy_from_settings("Phone-unlocked")
    until(lambda: "Phone-unlocked" in command("stats"), "first post-wake copy missing", 15)
    print(f"Sleep deferred retry; active notification after wake in {elapsed:.2f}s; first copy delivered",
          flush=True)


def recovery_checks(command, manager, app_pid):
    until(lambda: exists("已连接电脑", "自动读取中"), "missing active reader status")
    # Pause just as another reader exits. Use a previously verified control to
    # avoid waiting for a new accessibility dump while a retry is pending.
    x, y = control("暂停同步")
    second = service(READER)
    service(READER, second)
    if COMPONENT not in shell("dumpsys activity activities | grep topResumedActivity"):
        raise RuntimeError("Expected the application in the foreground")
    shell(f"input tap {x} {y}")
    until(lambda: not process_id(READER), "reader still alive after pause")
    require_absent(12, READER)
    until(lambda: exists("继续同步"), "pause not acknowledged")
    settings_search()
    copy_from_settings("Phone-paused")
    shell("am start -W -n " + COMPONENT)
    tap("继续同步")
    until(lambda: exists("已连接电脑", "自动读取中"), "reader did not resume")
    settings_search()
    copy_from_settings("Phone-resumed")
    until(lambda: "Phone-resumed" in command("stats"), "copy after resume missing")
    if "Phone-paused" in command("stats"):
        raise RuntimeError("Paused copy was captured")
    print("Pending restart cancelled, paused copy excluded, resumed reader delivered", flush=True)
    asleep_check(command)

    service(MANAGER, manager)
    until(lambda: not process_id(MANAGER) and not process_id(READER), "service shutdown incomplete")
    copy_from_settings("Phone-manual")
    require_absent(20, READER, MANAGER)
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("已连接电脑", "需启动 Shizuku"), "missing manual fallback status")
    until(lambda: notification("需启动 Shizuku"), "notification did not reflect manager loss")
    if process_id(APP) != app_pid or not command("stats").startswith("True True "):
        raise RuntimeError("Phone app or desktop session lost")
    if "Phone-manual" in command("stats"):
        raise RuntimeError("Clipboard sent without authorization")
    tap("发送剪贴板")
    until(lambda: "Phone-manual" in command("stats"), "manual fallback failed")
    require_absent(1, READER, MANAGER)
    print("Manager stopped, no service relaunch observed for 20s, manual fallback delivered", flush=True)


def start_diagnostics():
    tap("同步设置")
    sheet_action("同步设置", "运行统计")
    sheet_action("运行统计", "开始统计")
    sheet_action("运行统计", "完成", ("累计运行", r"读取中断\s*0\s*次", r"自动恢复\s*0\s*次"))
    # Reopen from the top in case the settings needed scrolling.
    sheet_action("同步设置", "完成")
    print("Diagnostics initially off; opted in with no prior reader events", flush=True)


def reopen_diagnostics():
    # A stopped process after deliberate pause is not an unexpected session exit.
    station.verify()
    preflight()
    until(lambda: exists("继续同步", "Phone-manual"), "expected paused service and manual sample")
    shell("am force-stop " + APP)
    until(lambda: not process_id(APP), "app did not stop")
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("继续同步", "Phone-manual"), "lost pairing, pause or history after restart")
    tap("同步设置")
    sheet_action("同步设置", "运行统计")


def check_diagnostics():
    reopen_diagnostics()
    # The second kill races an intentional pause. The death may or may not
    # have been observed, but resuming by hand must not count as recovery.
    sheet_action("运行统计", "停止并清空", (
        "累计运行", r"读取中断\s*[34]\s*次", r"自动恢复\s*2\s*次",
        r"电脑断线\s*[1-9]\d*\s*次", r"自动重连\s*[1-9]\d*\s*次",
        r"系统到限\s*0\s*次", r"异常结束\s*0\s*次",
    ))
    sheet_action("停止并清空统计？", "清空统计")
    sheet_action("运行统计", "完成", ("开始统计",))
    sheet_action("同步设置", "完成")
    reopen_diagnostics()
    sheet_action("运行统计", "完成", ("开始统计",))
    sheet_action("同步设置", "完成")
    print("Two automatic recoveries persisted; clearing preserved history, pairing and pause", flush=True)


def check_unexpected_end():
    start_diagnostics()
    tap("继续同步")
    until(lambda: exists("已连接电脑"), "connection missing before interruption")
    station.verify()
    preflight()
    shell("am force-stop " + APP)
    until(lambda: not process_id(APP), "force-stop failed")
    shell("am start -W -n " + COMPONENT)
    # Reopen twice after a forced exit. The same marker must not count twice.
    for attempt in range(2):
        if attempt:
            reopen_diagnostics()
        else:
            until(lambda: exists("继续同步"), "unexpected automatic start")
            tap("同步设置")
            sheet_action("同步设置", "运行统计")
        sheet_action("运行统计", "完成", (r"异常结束\s*1\s*次", r"系统到限\s*0\s*次",
                                     r"自动恢复\s*0\s*次", r"自动重连\s*0\s*次"))
        sheet_action("同步设置", "完成")
    print("One unclean exit persisted across two launches without phantom recoveries", flush=True)


def start_week(command):
    """Only the disposable station and named emulator may opt in to these counters."""
    station.verify()
    preflight()
    if command("week-state") != "True True Off" or command("week-start") != "True True Local":
        raise RuntimeError("Desktop week should require consent and initially contain no phone report")
    tap("同步设置")
    sheet_action("同步设置", "运行统计")
    sheet_action("运行统计", "开始 7 天诊断", ("7 天诊断 · 未开启", "开始统计"))
    if command("week-state") != "True True Local":
        raise RuntimeError("Phone reported before confirmation")
    sheet_action("开启 7 天诊断？", "开启诊断")
    sheet_action("运行统计", "完成", ("7 天诊断 · 记录中", "停止并清空诊断", "开始统计"))
    sheet_action("同步设置", "完成")
    until(lambda: command("week-state") == "True True Empty", "missing empty phone report", 30)
    command("browser")
    print("Both weekly summaries required opt-in; no earlier history was counted", flush=True)


def check_week(command):
    station.verify()
    preflight()
    until(lambda: command("week-state") == "True True Matched", "missing dual write counters", 30)
    print("One auto capture, both history arrivals and both real clipboard updates counted", flush=True)

    # A fresh post-restart report must preserve the counters without summing a
    # previously transmitted snapshot again. Pause before stopping the lab app.
    tap("暂停同步")
    until(lambda: not process_id(READER), "reader still active during diagnostic restart")
    until(lambda: exists("继续同步", "Desktop-fresh"), "pairing missing before restart")
    preflight()
    shell("am force-stop " + APP)
    until(lambda: not process_id(APP), "app did not stop")
    if options.downlink and options.upgrade:
        # Exercise the preview update with an active observation window.
        # The host checks the original start minute and all counters below.
        upgrade_companion()
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("继续同步", "Desktop-fresh"), "lost pairing or history after restart")
    tap("继续同步")
    until(lambda: exists("已连接电脑", "自动读取中"), "missing reader after diagnostic restart")
    until(lambda: command("week-state") == "True True Restored", "missing restored weekly counts", 30)
    # Let the coalesced disk write finish, then parse the saved file using
    # the production numeric-only reader, not just the in-memory counters.
    time.sleep(3)
    if command("week-file") != "True True Restored":
        raise RuntimeError("Incomplete or unreadable desktop file")
    if command("week-clear") != "True True Off":
        raise RuntimeError("Desktop clear failed")
    tap("同步设置")
    sheet_action("同步设置", "运行统计")
    sheet_action("运行统计", "停止并清空诊断", ("7 天诊断 · 记录中", "开始统计"))
    sheet_action("清空手机诊断？", "清空诊断")
    sheet_action("运行统计", "完成", ("7 天诊断 · 未开启", "开始统计"))
    sheet_action("同步设置", "完成")

    # Exercise real pastes in each direction again, with both recorders off.
    command("browser")
    settings_search()
    copy_from_settings("Phone-cleared")
    until(lambda: command("editor") == "True True Cleared", "desktop paste failed after clear")
    command("cleared")
    time.sleep(5)
    if focused() != ["Phone-cleared"]:
        raise RuntimeError("Synthetic Settings search lost focus after clear")
    shell("input keycombination 113 29; input keyevent 67; input keycombination 113 50")
    until(lambda: focused() == ["Desktop-cleared"], "phone paste failed after clear")
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("已连接电脑", "Desktop-cleared"), "missing phone history after clear")
    if command("week-state") != "True True Off":
        raise RuntimeError("Sync activity re-enabled desktop counters")
    print("Restart preserved counts; both summaries cleared without interrupting sync", flush=True)


def code_checks(command):
    """Only copy known synthetic fixtures in the lab Settings app. No SMS access."""
    station.verify()
    preflight()
    full, digits = "SMS OTP 123456 valid now", "017294"
    cancelled, mixed = "OTP 806153", "OTP 571830 password=sample"
    pending, disabled = "OTP 205973", "387521"

    def copy_sample(text):
        if not focused() or not re.fullmatch(r"[A-Za-z0-9 =-]+", text):
            raise RuntimeError("Expected synthetic Settings input")
        # Keep samples out of argv and exceptions. Paste back into the same field
        # to prove Ctrl+C worked even for items expected to be filtered out.
        script = ("input keycombination 113 29; input keyevent 67; input text "
                  + text.replace(" ", "%s")
                  + "; input keycombination 113 29; input keycombination 113 31\nexit\n")
        subprocess.run(["adb", "-s", SERIAL, "shell", "-T"], check=True, timeout=15,
                       input=script.encode("ascii"), stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        time.sleep(.5)
        shell("input keycombination 113 29; input keyevent 67; input keycombination 113 50")
        until(lambda: focused() == [text], "synthetic clipboard control failed")

    def history(*required):
        labels = {n.get("text") for n in tree().iter("node")
                  if n.get("package") == APP and n.get("class") == "android.widget.TextView"}
        if labels.intersection((cancelled, mixed, disabled)):
            raise RuntimeError("Filtered sample stored on phone")
        return labels.issuperset(required)

    tap("同步设置")
    sheet_action("同步设置", "同步验证码", checked=False)
    tap("取消")
    tap("完成")
    settings_search()
    copy_sample(cancelled)
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("自动读取中"), "reader unavailable after cancel")
    tap("发送剪贴板")
    if not history() or command("codes") != "True True":
        raise RuntimeError("Cancelled opt-in did not block sample")
    tap("同步设置")
    sheet_action("同步设置", "同步验证码", checked=False)
    tap("允许同步")
    tap("完成")
    settings_search()
    copy_sample(mixed)
    command("browser")
    copy_sample(full)
    until(lambda: command("editor") == "True True Full", "native editor did not paste full text")
    command("browser")
    copy_sample(digits)
    until(lambda: command("codes") == "True True Digits,Full", "unexpected desktop code history")
    until(lambda: command("editor") == "True True Digits", "native editor did not paste all digits")
    shell("am start -W -n " + COMPONENT)
    until(lambda: history(full, digits), "missing full local samples")
    print("Default off, cancel, mixed-secret exclusion and exact two-way history checks passed", flush=True)

    # Restart without unpairing. The third allowed sample is captured while
    # the desktop is offline. Disabling must remove its queue reference only.
    tap("暂停同步")
    until(lambda: not process_id(READER), "reader still active before restart")
    preflight()
    shell("am force-stop " + APP)
    until(lambda: not process_id(APP), "application still active")
    shell("am start -W -n " + COMPONENT)
    until(lambda: history(full, digits), "lost local code history after restart")
    tap("继续同步")
    until(lambda: exists("已连接电脑", "自动读取中"), "reader unavailable after restart")
    command("pause")
    until(lambda: exists("等待电脑连接"), "desktop pause not detected")
    settings_search()
    copy_sample(pending)
    shell("am start -W -n " + COMPONENT)
    until(lambda: history(pending), "missing local sample while offline")
    tap("同步设置")
    sheet_action("同步设置", "同步验证码", checked=True)
    tap("完成")
    command("resume")
    until(lambda: exists("已连接电脑", "自动读取中"), "reconnection not detected")
    settings_search()
    copy_sample(disabled)
    command("browser")
    copy_sample("Code-check")
    until(lambda: command("codes") == "True True Barrier,Digits,Full",
          "unexpected pending or disabled delivery, or ordinary send lost")
    until(lambda: command("editor") == "True True Ordinary", "native editor did not paste plain text")
    print("Native Windows paste after browser text passed for full, numeric and ordinary copies", flush=True)
    shell("am start -W -n " + COMPONENT)
    until(lambda: history("Code-check", pending, digits, full), "lost stored history after disable")
    print("Opt-in persisted; disable dropped queued code, retained history and allowed ordinary text",
          flush=True)


def latest_checks(command):
    """Check native clipboard results, not just the arrival of a history row."""
    station.verify()
    preflight()
    command("latest-start")
    settings_search()

    def prepare(name):
        if not focused() or name not in ("Phone-empty", "Phone-first", "Phone-last"):
            raise RuntimeError("Expected synthetic Settings input")
        shell(f"input keycombination 113 29; input keyevent 67; input text {name}; "
              "input keycombination 113 29")
        if focused() != [name]:
            raise RuntimeError("Could not prepare the synthetic copy")

    def paste(expected):
        def matches():
            shell("input keycombination 113 29; input keyevent 67; input keycombination 113 50")
            return focused() == [expected]
        if not focused():
            raise RuntimeError("Settings search lost focus")
        until(matches, "Android did not retain the latest eligible text")

    def desktop(expected):
        until(lambda: command("latest-check") == "True True " + expected,
              "Unexpected desktop clipboard, history or echo count: " + expected)

    # Desktop-fresh was already applied. Two new batches must each replace
    # the preceding remote write, including a batch larger than a wire page.
    for group in ("burst", "pages"):
        command(group)
        paste("Desktop-" + group)
    prepare("Phone-empty")
    command("empty")
    time.sleep(.15)
    shell("input keycombination 113 31")
    desktop("Empty")
    print("Repeated desktop writes, multi-page last item and empty Windows clipboard passed",
          flush=True)

    # Stage the earlier desktop notification, make a newer phone copy, then
    # deliver the stale desktop event. Prove arrival before checking Ctrl+V.
    prepare("Phone-last")
    command("desktop-first")
    time.sleep(.15)
    shell("input keycombination 113 31")
    command("publish-first")
    desktop("Phone")
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("Desktop-first", "Phone-last"), "late desktop sample did not arrive")
    settings_search()
    paste("Phone-last")

    # Reverse the order. Only three explicit phone copies may have advanced
    # the desktop inbound cursor, even after the final desktop write returns.
    prepare("Phone-first")
    shell("input keycombination 113 31")
    time.sleep(.15)
    command("desktop-last")
    paste("Desktop-last")
    desktop("Desktop")
    command("resume")
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("Phone-first", "Desktop-last"), "missing final copy history")
    print("Both cross-device copy orders converged without a phone echo", flush=True)


def reconnect_checks(command):
    """Disconnect only the disposable loopback peer. Never change the host or AVD network."""
    station.verify()
    preflight()
    command("live")
    settings_search()

    def prepare(sample):
        if not re.fullmatch("Phone-gap-(single|first|last|earlier|expired|paused)", sample) or not focused():
            raise RuntimeError("Expected synthetic Settings search")
        shell(f"input keycombination 113 29; input keyevent 67; input text {sample}")
        # Avoid another delayed accessibility dump in the short gap. The
        # exact second value is verified on the desktop after reconnect.
        if sample != "Phone-gap-last" and focused() != [sample]:
            raise RuntimeError("Failed to stage the synthetic phone sample")

    def offline():
        return command("stats").startswith("True False ")

    def copy():
        if not offline():
            raise RuntimeError("Sample was not copied during a disconnect")
        shell("input keycombination 113 29; input keycombination 113 31")
        time.sleep(.9)
        if not offline():
            raise RuntimeError("Connection returned before offline capture")

    def verify(name):
        def passed():
            result = command(name)
            if result == "True True Mismatch":
                raise RuntimeError(name + " history committed but Windows paste or sequence did not match")
            return result == "True True Passed"

        # The phone backs off to 30s. A long interruption may legitimately
        # restore TCP well after the 30s eligibility cutoff.
        until(passed, name + " history or cursor mismatch", 80)
        time.sleep(1.5)
        if command(name) != "True True Passed":
            raise RuntimeError(name + " changed after acknowledgement")
        print("Reconnect history, cursor and native Windows paste passed:", name, flush=True)

    # Test the first copy by itself. A successful second copy could mask a loss.
    prepare("Phone-gap-single")
    shell("input keyevent KEYCODE_SLEEP")
    try:
        until(lambda: "mWakefulness=Asleep" in shell("dumpsys power"), "Screen did not sleep")
        command("drop-short")
        until(offline, "Desktop did not disconnect while asleep", 4)
    finally:
        shell("input keyevent KEYCODE_WAKEUP; wm dismiss-keyguard")
    until(lambda: focused() == ["Phone-gap-single"], "Settings search lost on wake", 6)
    copy()
    verify("gap-single")

    # Both records must arrive, only the second can become the primary clip.
    prepare("Phone-gap-first")
    command("drop-short")
    until(offline, "No burst disconnect", 4)
    copy()
    prepare("Phone-gap-last")
    copy()
    verify("gap-burst")

    prepare("Phone-gap-earlier")
    command("drop-short")
    until(offline, "No short disconnect", 4)
    copy()
    command("local-during-gap")
    verify("gap-newer")

    prepare("Phone-gap-expired")
    command("drop-long")
    until(offline, "No long disconnect", 4)
    copy()
    # Measure from the end of Ctrl+C, not from the start of the outage.
    time.sleep(30)
    if not offline():
        raise RuntimeError("Stale history control reconnected too early")
    verify("gap-expired")

    prepare("Phone-gap-paused")
    command("drop-pause")
    until(offline, "Desktop did not pause", 4)
    copy()
    command("live")
    verify("gap-paused")
    command("resume")
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("已连接电脑", "自动读取中"), "Reader missing after reconnect checks")


def downlink_checks(command):
    """Exercise the same short interruption against a legacy or upgraded pair."""
    station.verify()
    preflight()
    command("live")

    def offline():
        return command("stats").startswith("True False ")

    def interrupt(sample, duration="short"):
        command("drop-" + duration)
        until(offline, "No desktop disconnect", 4)
        if sample == "desktop-awake":
            command("wake-desktop")
            time.sleep(.15)
        if not command(sample).startswith("True False "):
            raise RuntimeError("Desktop did not copy during the gap")
        started = time.monotonic()
        if sample == "desktop-earlier":
            copy_from_settings("Phone-newer")
            time.sleep(1)
            if not offline():
                raise RuntimeError("Phone copied after reconnect")
        elif sample == "desktop-paused":
            # A deliberate stop after enqueueing invalidates the listener's
            # continuity even if the new session connects within 30 seconds.
            command("pause")
            command("live")
        until(lambda: command("stats").startswith("True True "), "No automatic reconnect", 80)
        elapsed = time.monotonic() - started
        if (duration == "short" and elapsed >= 30) or (duration == "long" and elapsed <= 30):
            raise RuntimeError("Reconnect fell outside the intended test interval")
        time.sleep(3)
        return started

    def verify(expected, *rows):
        # Do the first Ctrl+V in Settings without opening TieU. Requiring the
        # row afterwards distinguishes a safe skip from a failed transmission.
        if not focused():
            raise RuntimeError("Lost Settings focus during disconnect")
        shell("input keycombination 113 29; input keyevent 67; input keycombination 113 50")
        matches = focused() == [expected]
        shell("am start -W -n " + COMPONENT)

        def arrived():
            labels = {n.get("text") for n in tree().iter("node") if n.get("package") == APP}
            return {"已连接电脑", *rows} <= labels

        until(arrived, "Missing downlink history: " + rows[0])
        if not matches:
            raise RuntimeError("History arrived but first Android paste mismatched: " + rows[0])

    def check_receipt(result):
        tap("同步设置")
        sheet_action("同步设置", "完成", (r"最近电脑来件\s*·\s*" + re.escape(result),))

    settings_search()
    interrupt("desktop-last")
    verify("Desktop-fresh" if options.downlink_legacy else "Desktop-last", "Desktop-last")
    if options.downlink_legacy:
        print("Reproduced legacy short gap: desktop history arrived but Settings pasted the old text",
              flush=True)
        command("resume")
        return
    check_receipt("已更新手机剪贴板")
    print("First Android paste and positive receipt after short desktop gap passed", flush=True)

    settings_search()
    interrupt("desktop-awake")
    verify("Desktop-awake", "Desktop-awake")
    print("First desktop copy after simulated Windows unlock reached Android paste", flush=True)

    # A full page must drain through an empty acknowledgement before writing.
    settings_search()
    interrupt("full")
    verify("Desktop-full", "Desktop-full", "Desktop-full-7")
    print("Exact eight-row downlink page selected its last copy", flush=True)

    # Reconnect during sleep. Allow the 30-second *admission* window to
    # expire while still asleep, then paste before opening the phone app.
    settings_search()
    shell("input keyevent KEYCODE_SLEEP")
    try:
        until(lambda: "mWakefulness=Asleep" in shell("dumpsys power"), "Screen did not sleep")
        until(lambda: notification("解锁后"), "Missing screen-off notification")
        started = interrupt("pages")
        time.sleep(max(0, 32 - (time.monotonic() - started)))
        if "mWakefulness=Asleep" not in shell("dumpsys power") or not notification("解锁后"):
            raise RuntimeError("Did not remain asleep and connected after reconnect")
    finally:
        shell("input keyevent KEYCODE_WAKEUP; wm dismiss-keyguard")
    until(focused, "Lost Settings search on wake")
    time.sleep(2)
    verify("Desktop-pages", "Desktop-pages", "Desktop-pages-10")
    print("Multi-page downlink while asleep passed on the first paste after unlock", flush=True)

    settings_search()
    interrupt("desktop-earlier")
    until(lambda: "Phone-newer" in command("stats"), "Missing newer phone upload")
    verify("Phone-newer", "Desktop-earlier", "Phone-newer")
    print("Newer phone copy survived the downlink", flush=True)
    for sample, row, duration in (("desktop-paused", "Desktop-paused", "short"),
                                  ("desktop-expired", "Desktop-expired", "long")):
        settings_search()
        interrupt(sample, duration)
        verify("Phone-newer", row)
        print("History arrived without replacing the phone clipboard:", row, flush=True)
    check_receipt("仅存历史，补传或超出实时范围")
    print("Verified Android history-only receipt after timeout", flush=True)
    command("resume")


def unlock_checks(command):
    """Only on the disposable AVD. Paste on wake before opening TieU or copying again."""
    station.verify()
    preflight()

    def asleep():
        return "mWakefulness=Asleep" in shell("dumpsys power")

    def check_paste(expected):
        until(focused, "Expected the synthetic Settings search after wake")
        time.sleep(2)
        if not focused():
            raise RuntimeError("Settings search lost focus")
        shell("input keycombination 113 29; input keyevent 67; input keycombination 113 50")
        if focused() != [expected]:
            raise RuntimeError("Unexpected clipboard after unlock or offline replay")

    # Keep the first batch asleep past the ordinary 30-second freshness limit.
    # In the second cycle, close the desktop only after the live transfer, then
    # enqueue a distinct, offline-only sample that must never win on reconnect.
    for group, seconds in (("pages", 36), ("burst", 8)):
        settings_search()
        shell("input keyevent KEYCODE_SLEEP")
        try:
            until(asleep, "Screen did not sleep")
            until(lambda: notification("解锁后"), "TieU did not observe screen off")
            if group == "pages" and options.unlock_restart:
                # Only terminate the verified synthetic reader, never the
                # manager. Delivery must survive recovery on the next unlock.
                service(READER, service(READER))
                until(lambda: not process_id(READER), "Reader still running while asleep")
            if not command(group).startswith("True True "):
                raise RuntimeError("Desktop disconnected before live sample")
            time.sleep(seconds)
            if not asleep() or not command("stats").startswith("True True "):
                raise RuntimeError("Expected an online, sleeping device")
            if group == "burst":
                command("pause")
                until(lambda: command("stats").startswith("True False "), "Desktop did not pause")
                command("desktop-first")
                command("publish-first")
                until(lambda: notification("解锁后", connected=False),
                      "Phone did not observe disconnect during sleep")
                if not asleep():
                    raise RuntimeError("Unexpected wake after disconnect")
        finally:
            shell("input keyevent KEYCODE_WAKEUP; wm dismiss-keyguard")
        if group == "pages" and options.unlock_restart:
            until(lambda: notification("自动读取中"), "Reader failed to recover on unlock", 15)
        check_paste("Desktop-" + group)
        shell("am start -W -n " + COMPONENT)
        if group == "burst":
            def all_three():
                labels = {n.get("text") for n in tree().iter("node") if n.get("package") == APP}
                return {"Desktop-burst", "Desktop-burst-1", "Desktop-burst-2"} <= labels
            until(all_three, "Missing one of the three locked transfers in history")
            print("Three separate history rows and only the last as primary clip", flush=True)
        else:
            until(lambda: exists("Desktop-pages"), "Missing locked transfer in history")
        print(f"First paste after {group} during sleep passed", flush=True)

    until(lambda: exists("等待电脑连接"), "Phone did not observe disconnect")
    command("resume")
    until(lambda: exists("已连接电脑", "Desktop-first"), "Offline history replay missing", 40)
    settings_search()
    check_paste("Desktop-burst")
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("已连接电脑", "自动读取中"), "Missing active reader after reconnect")
    print("Offline replay entered history without replacing the unlocked clipboard", flush=True)


def startup_checks(command):
    """Stop the paired desktop listener, keep the same phone reader and queue."""
    station.verify()
    preflight()
    settings_search()

    def copy_offline(*samples):
        if not command("stop-for-logon").startswith("True False"):
            raise RuntimeError("Test listener is still running")
        until(lambda: notification("自动读取中", connected=False), "Phone did not see offline PC")
        for sample_text in samples:
            if not focused():
                raise RuntimeError("Expected the isolated Settings input")
            shell(f"input keycombination 113 29; input keyevent 67; input text {sample_text}; "
                  "input keycombination 113 29; input keycombination 113 31")
            time.sleep(.8)
            if focused() != [sample_text]:
                raise RuntimeError("Incorrect Settings sample")

    # A blocked last copy must revoke the preceding ordinary URL. Prove
    # that Ctrl+C actually succeeded by pasting the synthetic digits locally.
    copy_offline("https://example.invalid/earlier", "000000")
    shell("input keycombination 113 29; input keyevent 67; input keycombination 113 50")
    if focused() != ["000000"]:
        raise RuntimeError("Filtered sample was not copied")
    command("logon")

    def skipped():
        result = command("logon-filtered")
        if result.endswith("Mismatch"):
            raise RuntimeError("Stale URL replayed after filtered last copy")
        return result.endswith("Passed")

    until(skipped, "Missing history-only receipt for superseded URL", 48)
    print("Filtered last copy prevented fallback to earlier URL", flush=True)

    def handoff(suffix, delay):
        link = "https://example.invalid/phone" + suffix
        copy_offline("Phone-initial" + suffix, link)

        def received():
            result = command("logon-paste")
            if result.endswith("Mismatch"):
                raise RuntimeError("History arrived but first Windows paste failed")
            return result.endswith("Passed")

        if options.startup_asleep:
            shell("input keyevent KEYCODE_SLEEP")
        try:
            if options.startup_asleep:
                until(lambda: notification("解锁后", connected=False), "Missing sleep while offline")
            time.sleep(delay)
            started = time.monotonic()
            command("logon")
            if options.cold_desktop:
                print(f"New silent desktop ready in {time.monotonic() - started:.2f}s", flush=True)
                # Model a fixed first action after process launch. Never poll the
                # receipt or retry a failed paste to turn a miss into a success.
                time.sleep(max(0, started + 5 - time.monotonic()))
                first = command("logon-first" + suffix)
                if first != "True True Passed":
                    print("First cold paste failed (paired, online, outcome):", first, flush=True)

                    def late_result():
                        state = command("logon-after")
                        if state.endswith("Waiting"):
                            return False
                        print(f"Late receipt at {time.monotonic() - started:.2f}s: {state}", flush=True)
                        return True

                    until(late_result, "Missed first paste, no receipt within follow-up window", 48)
                    raise RuntimeError("First paste missed at fixed cold desktop deadline")
                if time.monotonic() - started > 5.5:
                    raise RuntimeError("Cold desktop first paste scheduled too late")
            else:
                until(received, "Missing autostart handoff in Windows", 48)
            elapsed = time.monotonic() - started
            if options.startup_asleep and "mWakefulness=Asleep" not in shell("dumpsys power"):
                raise RuntimeError("Phone unexpectedly awake at first Windows paste")
            state = "asleep" if options.startup_asleep else "awake"
            print(f"Offline URL >30s, phone {state}, first Windows paste passed within {elapsed:.2f}s of restore",
                  flush=True)
        finally:
            if options.startup_asleep:
                shell("input keyevent KEYCODE_WAKEUP; wm dismiss-keyguard")
        if options.startup_asleep:
            until(lambda: notification("自动读取中"), "Missing reader after logon")
            if focused() != [link]:
                raise RuntimeError("Settings lost focus after logon")

    handoff("", 32)
    if options.cold_desktop:
        # Vary the retry phase and body. A stale clipboard cannot pass by
        # returning the preceding round's URL.
        handoff("-two", 34)
        handoff("-three", 36)

    passed, elapsed = first_on_wake(command, "desktop-awake", "Desktop-awake", 0)
    print(f"First Settings paste {elapsed:.2f}s from wake request including focus check, ok={passed}", flush=True)
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("已连接电脑", "自动读取中"), "Lost connection after first paste")
    return passed


def timed_input(action):
    # Same device elapsed clock as the app, truncated to 10 ms. Bound the
    # injection interval without adding an ADB round trip before the paste.
    stamp = "read tick rest < /proc/uptime; echo t=$tick"
    reply = shell(f"{stamp}; {action}; {stamp}")
    start, end = re.findall(r"^t=(\d+)\.(\d\d)$", reply, re.M)
    return tuple(int(sec) * 1000 + int(cs) * 10 for sec, cs in (start, end))


def wake_report(start, wake, paste):
    from wake_trace import TAG, MARKS
    labels = {name for points in MARKS.values() for _, name in points}
    log = adb("logcat", "-d", "-v", "raw", "-s", TAG + ":I")
    marks = [(int(ms), key) for key, ms in re.findall(r"^([a-z]+) (\d+)$", log, re.M)
             if key in labels and int(ms) >= start]
    if not marks:
        raise RuntimeError("Missing wake trace in dedicated test build")
    phases = " ".join(f"{label}={t-wake}" for t, label in sorted(marks))
    print(f"Wake ms, paste=[{paste[0]-wake},{paste[1]-wake+10}) {phases}", flush=True)


def first_on_wake(command, event, expected, before_wake, previous=None):
    # No delay after unlocking, no checking the app or waiting for a receipt.
    sleep = "input keycombination 113 29; input keyevent 67; input keyevent KEYCODE_SLEEP"
    if options.wake_trace:
        start, _ = timed_input(sleep)
    else:
        shell(sleep)
    try:
        until(lambda: notification("解锁后"), "Reader did not observe sleep")
        if options.wake_trace and "mWakefulness=Asleep" not in shell("dumpsys power | grep mWakefulness="):
            raise RuntimeError("Emulator was not asleep")
        if not command(event).startswith("True True"):
            raise RuntimeError("Desktop went offline before test copy")
        if before_wake:
            time.sleep(before_wake)
    finally:
        started = time.monotonic()
        wake = "input keyevent KEYCODE_WAKEUP; wm dismiss-keyguard"
        if options.wake_trace:
            wake_start, _ = timed_input(wake)
        else:
            shell(wake)
    # A full UI hierarchy dump waits for idle and can hide a slow update.
    # The search input was focused before sleep, so only check window focus.
    while "settings.intelligence" not in shell("dumpsys window | grep mCurrentFocus"):
        if time.monotonic() - started >= 6:
            raise RuntimeError("Settings did not regain focus after waking")
        time.sleep(.04)
    if options.wake_trace:
        paste = timed_input("input keycombination 113 50")
    else:
        shell("input keycombination 113 50")
    elapsed = time.monotonic() - started
    result = focused()
    if options.wake_trace:
        wake_report(start, wake_start, paste)
    if result != [expected]:
        category = "unfocused" if not result else "empty" if result == [""] else "unexpected"
        if result == [expected + expected]:
            category = "duplicate"
        elif previous and result == [previous]:
            category = "previous"
        elif previous and result == [previous + expected]:
            category = "appended"
        print("First Settings result:", category, flush=True)
    return result == [expected], elapsed


def wake_series(command):
    """Separate near-simultaneous wake from a one-second pick-up interval."""
    station.verify()
    preflight()
    command("live")
    settings_search()
    missed = 0
    previous = None
    alternating = 10 * options.wake_rounds
    total = alternating + (5 if options.wake_settled else 0)
    for i in range(1, total + 1):
        if not focused():
            raise RuntimeError("Missing Settings search before sleep")
        before_wake = (i - 1) % 2 if i <= alternating else 4.5
        expected = f"Desktop-wake-{i}"
        passed, elapsed = first_on_wake(command, "wake-sample", expected, before_wake, previous)
        previous = expected
        print(f"Wake {i}: pre-wake {before_wake}s, first paste {elapsed:.2f}s, ok={passed}", flush=True)
        if not passed:
            missed += 1
            # Diagnose delayed delivery without reclassifying the missed first attempt.
            time.sleep(2)
            if not focused():
                raise RuntimeError("Settings lost focus after first paste")
            shell("input keycombination 113 29; input keyevent 67; input keycombination 113 50")
            print("Follow-up paste reached the expected sample:", focused() == [expected], flush=True)
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("已连接电脑", "自动读取中"), "Lost connection during repeated wake")
    return missed


def sustained(command):
    """One numbered copy per direction per 10 s. Measure actual paste, not transport status."""
    import math
    import tempfile
    from phone_formats import build, PACKAGE

    station.verify()
    preflight()
    if shell("getprop ro.hardware") != "ranchu" or shell("pm path " + PACKAGE + " || true"):
        raise RuntimeError("Expected clean test fixture slot on ranchu")
    with tempfile.TemporaryDirectory(prefix="tieu-sustained-") as tmp:
        apk = build(Path(tmp), options.gradle)
        preflight()
        if "Success" not in adb("install", str(apk)):
            raise RuntimeError("Failed to install foreground fixture")
    component = PACKAGE + "/dev.tieu.mobile.Soak"

    def state():
        result = shell("dumpsys activity " + component + " | grep TIEU_LAB_RESULT || true")
        match = re.fullmatch(r"TIEU_LAB_RESULT ready (\d+) (\d+)", result)
        if not match:
            raise RuntimeError("Lost foreground fixture or wrong paste")
        return tuple(map(int, match.groups()))

    def pc_paste():
        answer = command("soak-check")
        if answer not in ("True True Waiting", "True True Passed"):
            raise RuntimeError("Unexpected native paste or disconnected peer")
        return answer.endswith("Passed")

    def wait_for(moment):
        now = time.monotonic()
        if now - moment > .5:
            raise RuntimeError("Schedule overrun: do not catch up by compressing samples")
        time.sleep(max(0, moment - now))

    down, up = [], []
    try:
        shell("am start -W -n " + component)
        time.sleep(.6)
        if state() != (0, 0) or not command("soak-start").startswith("True True"):
            raise RuntimeError("Invalid sustained test baseline")
        start = time.monotonic()
        for i in range(1, options.sustained + 1):
            target = start + (i - 1) * 10
            wait_for(target)
            before = time.monotonic()
            if not command("soak-send").startswith("True True"):
                raise RuntimeError("Desktop disconnected before copy")
            until(lambda: state() == (i, i - 1), f"No Android paste at sample {i}", 5)
            down.append(time.monotonic() - before)
            wait_for(target + 5)
            before = time.monotonic()
            shell(f"am start -W -n {component} --ei next {i} 2>/dev/null")
            until(pc_paste, f"No Windows paste at sample {i}", 5)
            up.append(time.monotonic() - before)
            if i == 1 or i % 10 == 0:
                print(f"Verified native pastes {i}/{options.sustained} per direction. "
                      f"Max seconds to phone {max(down):.2f}, to PC {max(up):.2f}", flush=True)

        time.sleep(4)  # allow echoes to arrive before comparing both cursors
        if state() != (i, i) or command("soak-end") != "True True Passed":
            raise RuntimeError("Mismatched delivery set or sequence, possible echo")
        for label, times in (("PC to phone", down), ("phone to PC", up)):
            good = sum(t <= 5 for t in times)
            rank = math.ceil(.95 * len(times))
            print(f"{label} pasted {len(times)}, within 5 s: {good}, "
                  f"p95: {sorted(times)[rank-1]:.3f} s, max: {max(times):.3f} s", flush=True)
            if good < rank:
                raise RuntimeError("Exceeded the paste latency target")
        shell("am start -W -n " + COMPONENT)
        until(lambda: exists("已连接电脑", f"LabPhone{i}", f"LabDesk{i}"), "Missing last history pair")
    finally:
        preflight()
        if "Success" not in adb("uninstall", PACKAGE):
            raise RuntimeError("Failed to remove foreground fixture")


def background(command, manager):
    missed = 0
    startup_wake = True
    app_pid = process_id(APP) if manager else None
    if manager and not app_pid:
        raise RuntimeError("Missing TieU process")
    if options.diagnostics:
        start_diagnostics()
        command("pause")
        until(lambda: exists("等待电脑连接"), "desktop offline status missing")
        command("resume")
        until(lambda: exists("已连接电脑"), "reconnection missing")
    if options.week:
        start_week(command)
    tap("同步设置")
    tap("后台自动读取")
    tap("继续")
    time.sleep(1.2)
    prompt = "moe.shizuku.privileged.api"
    if any(n.get("package") == prompt for n in tree().iter("node")):
        tap("Allow all the time", prompt)
    until(lambda: exists("正在读取新复制"), "reader unavailable")
    tap("自动更新手机剪贴板")
    tap("允许更新")
    tap("完成")
    settings_search()
    shell("input text Phone-auto; input keycombination 113 29; input keycombination 113 31")
    until(lambda: "Phone-auto" in command("stats"), "background upload failed")
    if options.week:
        until(lambda: command("editor") == "True True Auto", "weekly fixture did not reach native editor")
    time.sleep(5)
    command("fresh")
    time.sleep(5)
    if focused() != ["Phone-auto"]:
        raise RuntimeError("Settings search lost focus")
    shell("input keycombination 113 29; input keycombination 113 50")
    until(lambda: focused() == ["Desktop-fresh"], "background clipboard replacement failed")
    if manager:
        recover_reader(command)
    shell("am start -W -n " + COMPONENT)
    until(lambda: exists("Desktop-fresh"), "missing downloaded history")
    if options.week:
        check_week(command)
    if options.sustained:
        sustained(command)
    elif options.latest:
        latest_checks(command)
    elif options.startup:
        startup_wake = startup_checks(command)
    elif options.reconnect:
        reconnect_checks(command)
    elif options.downlink or options.downlink_legacy:
        downlink_checks(command)
    elif options.unlock:
        unlock_checks(command)
    if options.wake_series:
        missed = wake_series(command)
    if options.codes:
        code_checks(command)
    if manager:
        recovery_checks(command, manager, app_pid)
    tap("暂停同步")
    until(lambda: READER not in shell("ps -A"), "reader still active")
    if missed or not startup_wake:
        raise RuntimeError(f"Missed first pastes: after startup={int(not startup_wake)}, series={missed}")
    if options.diagnostics:
        check_diagnostics()
        check_unexpected_end()
    print("Opt-in background capture, live replacement and pause passed", flush=True)


def exercise():
    import cv2
    import numpy as np

    station.verify()
    preflight()
    if options.wake_series:
        version = shell("dumpsys package " + APP + " | grep versionName")
        if ("-wake-lab" in version) != options.wake_trace:
            raise RuntimeError("Use the timing APK only with --wake-trace")
    manager = service(MANAGER) if options.recovery else None
    shell("input keyevent KEYCODE_WAKEUP; wm dismiss-keyguard")
    shell("am start -W -n " + COMPONENT)
    tap("先在手机上使用")
    sample("Phone-before", "保存剪贴板")
    tap("同步设置")
    tap("手动输入")
    tap("input")
    binary = Path("tests/TieU.Desktop.Tests/bin/Release/net48/TieU.Desktop.Tests.exe").resolve()
    info = subprocess.STARTUPINFO()
    info.lpDesktop = station.station_name() + "\\Synthetic"

    def launch(mode):
        return subprocess.Popen([binary, mode], stdin=subprocess.PIPE, stdout=subprocess.PIPE,
                                creationflags=subprocess.CREATE_NO_WINDOW, startupinfo=info)

    process = launch("--companion")

    def command(name):
        nonlocal process
        if options.cold_desktop and name == "logon":
            if process.poll() != 0:
                raise RuntimeError("Previous desktop must exit before launching another")
            process = launch("--resume-companion")
        process.stdin.write((name + "\n").encode("ascii"))
        process.stdin.flush()
        line = process.stdout.readline().decode("ascii").strip()
        if not re.fullmatch(r"(True|False) (True|False)( [a-zA-Z,-]+)?", line):
            raise RuntimeError("Unexpected response from lab desktop")
        if options.cold_desktop and name == "stop-for-logon":
            # Return control to the phone only after the desktop is really gone.
            process.stdin.write(b"exit-for-logon\n")
            process.stdin.close()
            if process.wait(timeout=12) != 0:
                raise RuntimeError("Cold desktop exit failed")
            process.stdout.close()
            print("Isolated desktop exited before offline copies", flush=True)
        return line

    try:
        png = base64.b64decode(process.stdout.readline().strip(), validate=True)
        pixels = cv2.imdecode(np.frombuffer(png, np.uint8), cv2.IMREAD_GRAYSCALE)
        value = cv2.QRCodeDetector().detectAndDecode(pixels)[0]
        if not re.fullmatch(r"tieu://pair/1/10\.0\.2\.2/39768/[a-zA-Z0-9_-]{43}/[a-zA-Z0-9_-]{43}", value):
            raise RuntimeError("WPF QR verification failed")
        # Pipe the one-shot enrollment through stdin, not argv or either clipboard.
        if COMPONENT not in shell("dumpsys activity activities | grep topResumedActivity"):
            raise RuntimeError("Pairing page not visible")
        # On a busy AVD the input queue can drop part of a long key sequence.
        # Resubmit only while the original dialog is still foreground, never
        # submit the confirmation twice. Keep the invitation off the host argv.
        for attempt in range(2):
            if attempt:
                if not exists("手动输入", "下一步"):
                    raise RuntimeError("Pairing dialog moved during input")
                tap("input")
                shell("input keycombination 113 29; input keyevent 67")
            lines = ["input text " + value[i:i+20] for i in range(0, len(value), 20)]
            subprocess.run(["adb", "-s", SERIAL, "shell", "-T"], check=True, timeout=25,
                           input=("\nsleep .08\n".join(lines) + "\nexit\n").encode("ascii"),
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
            tap("下一步")
            if exists("同步已有历史", "确认配对"):
                break
        else:
            raise RuntimeError("Test invitation was not accepted in manual entry")
        tap("同步已有历史")
        if not any(n.get("package") == APP and n.get("text") == "同步已有历史"
                   and n.get("checked") == "true" for n in tree().iter("node")):
            raise RuntimeError("Test history consent was not selected")
        tap("确认配对")
        until(lambda: "Phone-before" in command("stats"), "phone history did not reach desktop")
        until(lambda: exists("Desktop-12"), "desktop pagination incomplete")
        print("Enrollment, history in both directions and 12-item paging passed", flush=True)
        command("screens")
        command("push")
        until(lambda: exists("Desktop-push"), "missing fresh desktop sample")
        sample("Phone-now", "发送剪贴板")
        until(lambda: "Phone-now" in command("stats"), "missing fresh phone sample")
        command("pause")
        # Pause disables *new* outbound samples, resume then simulate new local copy while phone stopped.
        tap("暂停同步")
        command("resume")
        command("offline")
        sample("Phone-later", "发送剪贴板")
        if "Phone-later" in command("stats"):
            raise RuntimeError("paused app sent data")
        shell("am force-stop " + APP)
        early_upgrade = options.upgrade and not (options.week and options.downlink)
        if early_upgrade:
            upgrade_companion()
        shell("am start -W -n " + COMPONENT)
        if early_upgrade:
            until(lambda: exists("Phone-later", "Phone-now", "Desktop-push"), "upgrade lost local history")
            print("In-place upgrade retained local and remote history", flush=True)
        tap("继续同步")
        until(lambda: "Phone-later" in command("stats"), "durable upload missing")
        until(lambda: exists("Desktop-offline"), "durable download missing")
        print("Both live directions, pause, restart and two offline queues passed", flush=True)
        if options.authorized:
            background(command, manager)
        expected = ["Phone-before", "Phone-later", "Phone-now"]
        if options.authorized:
            expected.append("Phone-auto")
        if options.downlink:
            expected.append("Phone-newer")
        if options.week:
            expected.append("Phone-cleared")
            until(lambda: command("week-state") == "True False Off", "phone did not disconnect on pause")
            if command("week-start") != "True False Local":
                raise RuntimeError("Could not re-enable desktop diagnostics before unlink")
        if manager:
            expected.extend(["Phone-recovered", "Phone-resumed", "Phone-unlocked", "Phone-manual"])
        if command("forget") != "False False " + ",".join(sorted(expected)):
            raise RuntimeError("unexpected desktop history after unlink")
        if options.week and command("week-state") != "False False Off":
            raise RuntimeError("Unlink did not remove desktop diagnostics")
    finally:
        if process.poll() is None and not process.stdin.closed:
            process.stdin.write(b"end\n")
            process.stdin.flush()
        if process.wait(timeout=12) != 0:
            raise RuntimeError("Private WPF companion exited with error")


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--isolated-avd", action="store_true")
    mode.add_argument("--desktop-only", action="store_true")
    mode.add_argument("--idle-check", action="store_true", help="compare desktop heartbeats and silence in isolation")
    parser.add_argument("--authorized", action="store_true", help="lab emulator with Shizuku 13 running")
    parser.add_argument("--release", action="store_true", help="exercise the signed public application")
    parser.add_argument("--codes", action="store_true", help="verify optional phone-to-PC code sync")
    # These checks intentionally reuse the same unique companion fixtures.
    copies = parser.add_mutually_exclusive_group()
    copies.add_argument("--latest", action="store_true", help="verify last-copy precedence on both devices")
    copies.add_argument("--sustained", type=int, choices=(2, 100),
                        help="timed bidirectional samples on a clean authorized AVD (2 for smoke, 100 for acceptance)")
    parser.add_argument("--gradle", default="gradle", help="offline Gradle for the sustained test fixture")
    copies.add_argument("--startup", action="store_true", help="verify login handoff and first paste on wake")
    parser.add_argument("--wake-series", action="store_true", help="ten timed first pastes after simulated wake")
    parser.add_argument("--wake-rounds", type=int, choices=(1, 2, 3), default=1,
                        help="batches of ten alternating wake samples with distinct contents")
    parser.add_argument("--wake-settled", action="store_true", help="five additional pre-wake 4.5 s control cases")
    parser.add_argument("--wake-trace", action="store_true", help="measure only the disposable wake lab build")
    copies.add_argument("--reconnect", action="store_true", help="verify phone copies across short and long reconnects")
    copies.add_argument("--downlink", action="store_true", help="verify desktop copies across reconnects")
    copies.add_argument("--downlink-legacy", action="store_true", help="reproduce pre-0.1.9 history-only delivery")
    copies.add_argument("--unlock", action="store_true", help="verify first paste after wake and offline replay")
    parser.add_argument("--week", action="store_true",
                        help="exercise summaries; with --downlink --upgrade update during observation")
    parser.add_argument("--startup-asleep", action="store_true", help="keep phone asleep through PC logon")
    parser.add_argument("--cold-desktop", action="store_true", help="replace the whole test host at each logon")
    parser.add_argument("--unlock-restart", action="store_true", help="also stop the lab reader while asleep")
    parser.add_argument("--upgrade", action="store_true",
                        help="start with a supported earlier phone preview through 0.1.10 on the isolated AVD")
    parser.add_argument("--recovery", action="store_true", help="exercise reader loss and stop lab Shizuku")
    parser.add_argument("--diagnostics", action="store_true", help="verify opt-in local recovery counters")
    options = parser.parse_args()
    if options.release:
        if not options.isolated_avd or options.upgrade or options.wake_trace:
            parser.error("Release tests require the isolated emulator and cannot use preview APKs")
        APP = "dev.tieu.android"
        COMPONENT = APP + "/dev.tieu.mobile.MainActivity"
        READER = APP + ":reader"
    if (options.wake_trace or options.wake_settled or options.wake_rounds != 1) and not options.wake_series:
        parser.error("Wake timings require --wake-series")
    if options.wake_trace and options.upgrade:
        parser.error("Never use the trace build for upgrades")
    if options.sustained and (options.week or options.codes):
        parser.error("Run --sustained separately from --week or --codes")
    if options.wake_series and (options.week or options.codes or options.sustained or options.latest
                                or options.reconnect or options.downlink or options.downlink_legacy):
        parser.error("Run --wake-series separately or with --startup or --unlock")
    if options.week and (options.latest or options.startup or options.reconnect or options.downlink_legacy or options.unlock):
        parser.error("--week may only be combined with --downlink among the clipboard checks")
    if options.upgrade and not options.isolated_avd:
        parser.error("--upgrade requires --isolated-avd")
    if (options.startup_asleep or options.cold_desktop) and not options.startup:
        parser.error("--startup-asleep and --cold-desktop require --startup")
    if options.unlock_restart and not options.unlock:
        parser.error("--unlock-restart requires --unlock")
    if options.codes and (not options.isolated_avd or not options.authorized or options.recovery):
        parser.error("--codes requires --isolated-avd --authorized without --recovery")
    clipboard_checks = (options.latest or options.sustained or options.wake_series or options.startup
                        or options.unlock or options.reconnect or options.week or options.downlink
                        or options.downlink_legacy)
    if clipboard_checks and (
            not options.isolated_avd or not options.authorized or options.recovery):
        parser.error("Clipboard checks require --isolated-avd --authorized without --recovery")
    if options.diagnostics and not (options.isolated_avd and options.authorized and options.recovery):
        parser.error("--diagnostics requires --isolated-avd --authorized --recovery")
    if options.recovery and not (options.isolated_avd and options.authorized):
        parser.error("--recovery requires --isolated-avd --authorized")
    extended = options.diagnostics or clipboard_checks
    budget = 720 if extended else 540 if options.recovery or options.codes else 360
    if options.sustained:
        budget += 10 * options.sustained
    if options.wake_settled:
        budget += 180
    if options.wake_series and (options.startup or options.unlock):
        budget += 360
    budget += 240 * (options.wake_rounds - 1)
    station.run(desktop if options.desktop_only or options.idle_check else exercise, budget)
