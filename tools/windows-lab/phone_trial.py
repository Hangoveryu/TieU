"""Owner-assisted Wi-Fi trial, no ADB or production profile. Use --private-wifi.
The only visible UI is a temporary pairing QR and synthetic delivery status.
"""
import argparse
import base64
import os
from pathlib import Path
import subprocess
import threading
import time
import uuid
import msvcrt
import win32event
import win32process
import win32service
import station


class TrialProcess:
    """STARTUPINFO.lpDesktop must be passed to CreateProcess, not Popen's reduced copy."""
    def __init__(self, binary, name):
        read_in, write_in = os.pipe()
        read_out, write_out = os.pipe()
        self.stdin = os.fdopen(write_in, "wb", buffering=0)
        self.stdout = os.fdopen(read_out, "rb")
        info = win32process.STARTUPINFO()
        info.lpDesktop = name + "\\Synthetic"
        info.dwFlags = subprocess.STARTF_USESTDHANDLES
        try:
            with open(os.devnull, "wb") as null:
                for fd in (read_in, write_out, null.fileno()):
                    os.set_inheritable(fd, True)
                info.hStdInput = msvcrt.get_osfhandle(read_in)
                info.hStdOutput = msvcrt.get_osfhandle(write_out)
                info.hStdError = msvcrt.get_osfhandle(null.fileno())
                self.handle, thread, _, _ = win32process.CreateProcess(
                    str(binary), subprocess.list2cmdline([str(binary), "--device-trial"]),
                    None, None, True, subprocess.CREATE_NO_WINDOW | 0x400,
                    {**os.environ, "TIEU_DESKTOP": info.lpDesktop}, str(station.root), info)
                thread.Close()
        finally:
            os.close(read_in)
            os.close(write_out)

    def poll(self):
        if win32event.WaitForSingleObject(self.handle, 0) == win32event.WAIT_TIMEOUT:
            return None
        return win32process.GetExitCodeProcess(self.handle)

    def wait(self, timeout):
        if win32event.WaitForSingleObject(self.handle, timeout * 1000) == win32event.WAIT_TIMEOUT:
            raise TimeoutError("Desktop trial has not exited")
        return self.poll()


def open_session():
    name = "TieULab-" + uuid.uuid4().hex
    station.lab.mkdir(exist_ok=True, parents=True)
    old = win32service.GetProcessWindowStation()
    window_station = win32service.CreateWindowStation(name, 0, 0x37F, None)
    try:
        window_station.SetProcessWindowStation()
        desktop = win32service.CreateDesktop("Synthetic", 0, 0x1FF, None)
    finally:
        old.SetProcessWindowStation()
    command = Path("tests/TieU.Desktop.Tests/bin/Release/net48/TieU.Desktop.Tests.exe").resolve()
    task = TrialProcess(command, name)
    return task, desktop, window_station


def show(task, image):
    import tkinter as tk
    import ctypes
    root = tk.Tk()
    root.title("贴友 · 仅供本次局域网联调")
    root.configure(bg="#f6f8fc")
    root.resizable(False, False)
    root.geometry("+110+75")
    root.update_idletasks()
    # Protect the one-use code against standard Windows screenshot APIs.
    station.user32.GetAncestor.restype = ctypes.c_void_p
    hwnd = station.user32.GetAncestor(ctypes.c_void_p(root.winfo_id()), 2)
    if not station.user32.SetWindowDisplayAffinity(ctypes.c_void_p(hwnd), 0x11):
        root.destroy()
        raise RuntimeError("Screen capture exclusion unavailable")
    status = tk.StringVar(value="用贴友手机版扫码配对")
    hint = tk.StringVar(value="只在自己的手机上扫描，二维码两分钟内有效。")
    tk.Label(root, textvariable=status, font=("Microsoft YaHei UI", 14, "bold"),
             bg="#f6f8fc", fg="#162944", pady=16).pack()
    qr = tk.PhotoImage(data=image, format="png")
    code = tk.Label(root, image=qr, borderwidth=0)
    code.pack(padx=36)
    tk.Label(root, textvariable=hint, font=("Microsoft YaHei UI", 11), padx=18, pady=18,
             fg="#365576", bg="#f6f8fc", justify="center", width=42, wraplength=392).pack()
    tk.Button(root, text="结束本次测试", command=root.destroy, padx=12, pady=5).pack(pady=(0, 16))
    state = [0]
    started = time.monotonic()

    def observe():
        for line in task.stdout:
            if not line.strip().isdigit() or int(line) > 63:
                break
            state[0] = int(line)
            value = state[0]
            print("paired", bool(value & 8), "online", bool(value & 16),
                  "sample1", bool(value & 1), "sample2", bool(value & 2),
                  "sample4", bool(value & 4), "queued3", bool(value & 32), flush=True)

    def update():
        nonlocal qr
        if task.poll() is not None or time.monotonic() - started > 910:
            root.destroy()
            return
        v = state[0]
        if v & 8:
            if qr:
                code.destroy()
                qr = None
            status.set("已连接手机" if v & 16 else "等待手机重连")
            seen = "  ·  ".join(f"TieU{i}" for i in [1, 2, 4] if v & i) or "暂无测试记录"
            next_step = ("请在手机上核对 TieU3" if v & 32 else
                         "稍后将发送 TieU3" if v & 2 else "等待手机发送 TieU2")
            hint.set(f"电脑已收到   {seen}\n\n{next_step}\n只使用测试文字，完成后请暂停同步。")
        root.after(250, update)

    threading.Thread(target=observe, daemon=True).start()
    root.after(250, update)
    root.mainloop()


def trial():
    process, desktop, window_station = open_session()
    try:
        line = process.stdout.readline(60000).strip()
        if not base64.b64decode(line, validate=True).startswith(b"\x89PNG\r\n\x1a\n"):
            raise RuntimeError("Cannot prepare pairing, check the selected network and port")
        show(process, line)
    finally:
        try:
            process.stdin.close()
            if process.wait(timeout=12) != 0:
                raise RuntimeError("Desktop trial failed")
        finally:
            desktop.CloseDesktop()
            window_station.CloseWindowStation()
    print("Closed the temporary session and removed the pairing.", flush=True)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--private-wifi", required=True, action="store_true")
    parser.parse_args()
    trial()
