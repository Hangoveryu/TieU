using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace TieU.Input.Tests;

internal static partial class Program
{
  // 只允许同一随机窗口站、同一个 Job 中的无文件系统记事本。测试端不接受命令行 HWND。
  private static int PrivateNotepad()
  {
    string station = VerifyStation();
    static long Number(string key) => long.Parse(Environment.GetEnvironmentVariable("TIEU_NP_" + key)!);
    uint pid = checked((uint)Number("PID")), tid = checked((uint)Number("TID"));
    uint runner = checked((uint)Number("RUNNER"));
    IntPtr root = new(Number("ROOT")), edit = new(Number("EDIT")), host = new(Number("HOST"));
    int total = checked((int)Number("COUNT"));
    long birth = Number("BIRTH");
    if (pid == 0 || tid == 0 || runner == pid || total is < 1 or > 100 ||
        root == IntPtr.Zero || edit == IntPtr.Zero || edit == root || host == IntPtr.Zero) return 10;

    using var app = Native.OpenProcess(0x0400, false, pid);
    using var owner = Native.OpenProcess(0x0400, false, runner);
    if (app.IsInvalid || owner.IsInvalid) return 11;
    using (var job = OpenJobObject(4, false, station + "-job"))
    {
      using var self = Native.OpenProcess(0x0400, false, Native.GetCurrentProcessId());
      if (job.IsInvalid || !Member(app, job) || !Member(owner, job) || !Member(self, job)) return 12;
    }

    var path = new StringBuilder(1024);
    int length = path.Capacity;
    string notepad = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "notepad.exe");
    if (!Native.QueryFullProcessImageName(app, 0, path, ref length) ||
        !string.Equals(path.ToString(), notepad, StringComparison.OrdinalIgnoreCase)) return 13;

    bool Host() => Native.GetWindowThreadProcessId(host, out uint actual) != 0 && actual == runner &&
      SameClass(host, "TieU.Notepad." + station);

    bool Target()
    {
      const long visible = 0x10000000, child = 0x40000000, protectedFlags = 0x20 | 0x800;
      return VerifyStation() == station && Host() &&
        GetExitCodeProcess(app, out uint status) && status == 259 &&
        Native.GetProcessTimes(app, out long started, out _, out _, out _) && started == birth &&
        Native.GetWindowThreadProcessId(root, out uint topPid) == tid && topPid == pid &&
        Native.GetWindowThreadProcessId(edit, out uint boxPid) == tid && boxPid == pid &&
        ObjectName(GetThreadDesktop(tid)) == "Synthetic" && Native.GetAncestor(root, Native.ParentRoot) == root &&
        Native.GetAncestor(edit, Native.ParentRoot) == root && GetParent(edit) == root &&
        SameClass(root, "Notepad") && SameClass(edit, "Edit") &&
        Native.GuiInfo.Read(tid, out var gui) && gui.Active == root && gui.Focus == edit &&
        Native.IsWindowEnabled(root) && Native.IsWindowEnabled(edit) && IsZoomed(root) && !Native.IsIconic(root) &&
        (Native.GetWindowLongPtr(root, -16).ToInt64() & visible) != 0 &&
        (Native.GetWindowLongPtr(edit, -16).ToInt64() & (visible | child | 4 | protectedFlags)) == (visible | child | 4) &&
        Ask(edit, 0x00d2) == 0;
    }

    if (!Target() || Ask(edit, 0x000e) != 0 || Ask(edit, 0x00b8) != 0 || Ask(edit, 0x00b0) != 0) return 14;
    var system = new WindowsFocusSystem();
    Native.GuiInfo.Read(tid, out var initial);
    var previous = PanelPlacement.Caret(initial);
    for (int i = 0; i < total; i++)
    {
      if (!Target()) return 15;
      ulong sequence = Ask(host, 0x8101, i);
      if (sequence is 0 or > uint.MaxValue || !Target() || GetClipboardOwner() != host ||
          Native.GetClipboardSequenceNumber() != sequence || Native.GetForegroundWindow() != IntPtr.Zero) return 16;

      // 非交互站无法授权生产前台会话。仅在确认目标后单独调用原生定向传输。
      var timer = Stopwatch.StartNew();
      var sent = WindowsFocusSystem.DirectPaste(edit, 110);
      timer.Stop();
      if (sent != PasteOutcome.Sent) return 17;
      // 给记事本自己的消息循环留出更新时间。此等待不计入消息往返耗时。
      Thread.Sleep(25);
      if (!Target() || Native.GetClipboardSequenceNumber() != sequence || GetClipboardOwner() != host) return 18;

      int flags = 0;
      if (Native.GuiInfo.Read(tid, out var gui))
      {
        if (gui.Active == root) flags |= 1;
        if (gui.Focus == edit) flags |= 2;
        if (gui.Caret == edit && PanelPlacement.Caret(gui) is { } anchor)
        {
          flags |= 4;
          if (Native.GetWindowRect(edit, out var frame) && frame.Bounds.Contains(anchor)) flags |= 8;
          if (previous.HasValue && previous.Value.Location != anchor.Location) flags |= 64;
          previous = anchor;
        }
      }
      if (Native.IsWindowVisible(root) && Native.IsWindowVisible(edit)) flags |= 16;
      if (system.Inspect(root)?.Kind == EditorKind.NativeEdit) flags |= 32;
      if ((flags & 15) != 15) return 20;
      long elapsed = (long)Math.Round(timer.Elapsed.TotalMilliseconds * 10000);
      if (Ask(host, 0x8102, i, (elapsed << 8) | (byte)flags) != 1) return 19;
    }
    return 0;
  }

  private static ulong Ask(IntPtr hwnd, uint message, long first = 0, long second = 0) =>
    Native.SendMessageTimeout(hwnd, message, new IntPtr(first), new IntPtr(second), Native.SendFlags,
      1200, out var result) != IntPtr.Zero ? result.ToUInt64() : ulong.MaxValue;

  private static bool SameClass(IntPtr hwnd, string expected)
  {
    var text = new StringBuilder(128);
    return Native.GetClassName(hwnd, text, text.Capacity) > 0 &&
      string.Equals(text.ToString(), expected, StringComparison.OrdinalIgnoreCase);
  }

  private static bool Member(SafeFileHandle process, SafeFileHandle job) =>
    IsProcessInJob(process, job, out bool inside) && inside;

  [DllImport("kernel32", CharSet = CharSet.Unicode)]
  private static extern SafeFileHandle OpenJobObject(uint access, bool inherit, string name);
  [DllImport("kernel32")] private static extern bool IsProcessInJob(SafeFileHandle process, SafeFileHandle job, out bool inside);
  [DllImport("kernel32")] private static extern bool GetExitCodeProcess(SafeFileHandle process, out uint status);
  [DllImport("user32")] private static extern IntPtr GetParent(IntPtr window);
  [DllImport("user32")] private static extern bool IsZoomed(IntPtr window);
  [DllImport("user32")] private static extern IntPtr GetClipboardOwner();
}
