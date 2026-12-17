using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace TieU.ForegroundLab;

// 专用于 Win10 经典无文件记事本。不查找已有实例、标题或文件，不接受进程转交。
internal sealed class NotepadTarget : IDisposable
{
  private ProcessInfo original;
  private uint input;
  private bool confirmed, interrupted;
  internal uint Pid => original.Pid;
  internal IntPtr Window { get; private set; }
  internal IntPtr Edit { get; private set; }

  internal static bool Supported(Version version, bool x64, bool workstation) =>
    x64 && workstation && version.Major == 10 && version.Minor == 0 && version.Build is >= 10240 and <= 19045;

  internal static bool IsSupportedNow()
  {
    const uint productType = 0x80;
    var info = new Edition { Size = Marshal.SizeOf<Edition>(), ProductType = 1 };
    bool workstation = VerifyVersionInfo(ref info, productType, VerSetConditionMask(0, productType, 1));
    return Supported(Environment.OSVersion.Version, Environment.Is64BitProcess, workstation);
  }

  internal static bool Tokens(string expected)
  {
    if (expected.Length is not (37 or 74)) return false;
    for (int offset = 0; offset < expected.Length; offset += 37)
      if (expected.Substring(offset, 5) != "TieU-" ||
          !Guid.TryParseExact(expected.Substring(offset + 5, 32), "N", out var id) || id == Guid.Empty)
        return false;
    return expected.Length == 37 || expected.Substring(0, 37) != expected.Substring(37);
  }

  internal async Task StartAsync(IntPtr panel)
  {
    if (!IsSupportedNow() ||
        !Native.OwnedBy(panel, Native.GetCurrentProcessId()) || Native.GetForegroundWindow() != panel)
      throw new InvalidOperationException();
    string directory = Environment.GetFolderPath(Environment.SpecialFolder.System);
    string exe = Path.Combine(directory, "notepad.exe");
    var startup = new Startup { Size = Marshal.SizeOf<Startup>(), Flags = 1, Show = 3 };
    input = LastInput();
    // 只授予当前测试进程，系统仍可禁止激活。没有向记事本或其他进程授予全局权限。
    AllowSetForegroundWindow(Native.GetCurrentProcessId());
    if (string.IsNullOrEmpty(directory) || Native.GetForegroundWindow() != panel ||
        !CreateProcess(exe, new StringBuilder("\"" + exe + "\""), IntPtr.Zero, IntPtr.Zero, false, 0, IntPtr.Zero, directory,
          ref startup, out original)) throw new InvalidOperationException();

    int size = 1024;
    var path = new StringBuilder(size);
    if (!Alive() || Pid != GetProcessId(original.Process) || original.Tid != GetThreadId(original.Thread) ||
        !QueryFullProcessImageName(original.Process, 0, path, ref size) ||
        !exe.Equals(path.ToString(), StringComparison.OrdinalIgnoreCase)) throw new InvalidOperationException();

    var timer = Stopwatch.StartNew();
    while (timer.ElapsedMilliseconds < 3500 && Alive())
    {
      IntPtr front = Native.GetForegroundWindow();
      if (front != IntPtr.Zero && front != panel && !Own(front)) break;
      if (Identify(out var root, out var edit))
      {
        Window = root;
        Edit = edit;
        if (!Matches("") || Send(0x00b8) != 0 || Send(0x00b0) != 0) break; // EM_GETMODIFY, EM_GETSEL
        confirmed = true;
        return;
      }
      await Task.Delay(20);
    }
    throw new InvalidOperationException();
  }

  private bool Alive()
  {
    if (interrupted || original.Process == IntPtr.Zero || original.Thread == IntPtr.Zero ||
        WaitForSingleObject(original.Process, 0) != 258 || WaitForSingleObject(original.Thread, 0) != 258 ||
        LastInput() != input) interrupted = true;
    return !interrupted;
  }

  private bool Own(IntPtr hwnd) => hwnd != IntPtr.Zero &&
    GetWindowThreadProcessId(hwnd, out uint pid) == original.Tid && pid == Pid;

  private static string Class(IntPtr hwnd)
  {
    var text = new StringBuilder(128);
    return GetClassName(hwnd, text, text.Capacity) > 0 ? text.ToString() : "";
  }

  private bool Identify(out IntPtr root, out IntPtr edit)
  {
    root = edit = IntPtr.Zero;
    var top = new List<IntPtr>();
    if (!EnumThreadWindows(original.Tid, (h, _) => { if (IsWindowVisible(h)) top.Add(h); return true; }, IntPtr.Zero) ||
        top.Count != 1 || !Own(top[0]) || Class(top[0]) != "Notepad" || !IsWindowEnabled(top[0]) ||
        GetWindow(top[0], 4) != IntPtr.Zero) return false;
    root = top[0];
    var controls = new List<IntPtr>();
    EnumChildWindows(root, (h, _) => { controls.Add(h); return true; }, IntPtr.Zero);
    foreach (var hwnd in controls)
    {
      if (!Own(hwnd) || GetParent(hwnd) != root) return false;
      string type = Class(hwnd);
      if (type == "msctls_statusbar32") continue;
      if (type != "Edit" || edit != IntPtr.Zero) return false;
      edit = hwnd;
    }
    return Usable(root, edit);
  }

  private bool Usable(IntPtr root, IntPtr edit)
  {
    if (!Alive() || !Own(root) || !Own(edit) || GetParent(edit) != root ||
        Class(root) != "Notepad" || Class(edit) != "Edit" || !IsWindowVisible(edit) || !IsWindowEnabled(edit)) return false;
    long style = GetWindowLongPtr(edit, -16).ToInt64();
    return (style & (4 | 0x20 | 0x800)) == 4; // 多行、非密码、非只读
  }

  internal bool Current => confirmed && Usable(Window, Edit);

  private long Send(uint message, int size = 0, IntPtr buffer = default)
  {
    if (!Usable(Window, Edit) || SendMessageTimeout(Edit, message, new IntPtr(size), buffer,
        0x23, 100, out var result) == IntPtr.Zero) throw new InvalidOperationException();
    return result.ToInt64();
  }

  internal bool Matches(string expected)
  {
    if ((expected.Length != 0 && !Tokens(expected)) || Send(0x000e) != expected.Length) return false;
    if (expected.Length == 0) return true;
    // 只在长度精确吻合后作有限比较。多留一字符检测并发追加，不构造包含控件正文的字符串。
    int capacity = expected.Length + 2;
    IntPtr buffer = Marshal.AllocHGlobal(capacity * 2);
    try
    {
      if (Send(0x000d, capacity, buffer) != expected.Length) return false;
      for (int i = 0; i < expected.Length; i++)
        if (Marshal.ReadInt16(buffer, 2 * i) != expected[i]) return false;
      return Marshal.ReadInt16(buffer, 2 * expected.Length) == 0 && Send(0x000e) == expected.Length;
    }
    finally
    {
      for (int i = 0; i < capacity; i++) Marshal.WriteInt16(buffer, 2 * i, 0);
      Marshal.FreeHGlobal(buffer);
    }
  }

  internal bool AtEnd(string expected)
  {
    int n = expected.Length;
    return Matches(expected) && Send(0x00b0) == ((n << 16) | n);
  }

  internal bool CloseKnown(string expected, bool uninterrupted)
  {
    if (original.Process == IntPtr.Zero || WaitForSingleObject(original.Process, 0) == 0) return true;
    try
    {
      if (!uninterrupted || !Current || !Identify(out var root, out var edit) ||
          root != Window || edit != Edit || !AtEnd(expected)) return false;
      if (expected.Length == 0)
      {
        if (Send(0x00b8) != 0 || !Current || !PostMessage(Window, 0x0010, IntPtr.Zero, IntPtr.Zero)) return false;
      }
      else
      {
        // 只对本次创建并持有的原始进程句柄操作。禁止重新按 PID 查找或点按保存对话框。
        if (!Tokens(expected) || !Current || !TerminateProcess(original.Process, 0)) return false;
      }
      return WaitForSingleObject(original.Process, 1500) == 0;
    }
    catch { return false; }
  }

  private static uint LastInput()
  {
    var info = new LastEvent { Size = 8 };
    if (!GetLastInputInfo(ref info)) throw new InvalidOperationException();
    return info.Time;
  }

  public void Dispose()
  {
    if (original.Thread != IntPtr.Zero) CloseHandle(original.Thread);
    if (original.Process != IntPtr.Zero) CloseHandle(original.Process);
    original = default;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct Startup
  {
    public int Size;
    public IntPtr Reserved, Desktop, Title;
    public uint X, Y, Width, Height, Columns, Rows, Fill, Flags;
    public ushort Show, ReservedSize;
    public IntPtr ReservedData, Input, Output, Error;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct ProcessInfo { public IntPtr Process, Thread; public uint Pid, Tid; }
  [StructLayout(LayoutKind.Sequential)]
  private struct LastEvent { public uint Size, Time; }
  [StructLayout(LayoutKind.Explicit, Size = 284)]
  private struct Edition // OSVERSIONINFOEXW
  {
    [FieldOffset(0)] public int Size;
    [FieldOffset(282)] public byte ProductType;
  }

  private delegate bool Visitor(IntPtr hwnd, IntPtr data);
  [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool CreateProcess(string application,
    StringBuilder command, IntPtr processSecurity, IntPtr threadSecurity, bool inherit, uint flags, IntPtr environment,
    string directory, ref Startup startup, out ProcessInfo process);
  [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(
    IntPtr process, uint flags, StringBuilder path, ref int length);
  [DllImport("kernel32")] private static extern uint GetProcessId(IntPtr process);
  [DllImport("kernel32")] private static extern uint GetThreadId(IntPtr thread);
  [DllImport("kernel32", CharSet = CharSet.Unicode)] private static extern bool VerifyVersionInfo(
    ref Edition info, uint type, ulong mask);
  [DllImport("kernel32")] private static extern ulong VerSetConditionMask(ulong mask, uint type, byte condition);
  [DllImport("kernel32")] private static extern uint WaitForSingleObject(IntPtr handle, uint timeout);
  [DllImport("kernel32")] private static extern bool CloseHandle(IntPtr handle);
  [DllImport("kernel32")] private static extern bool TerminateProcess(IntPtr process, uint status);
  [DllImport("user32")] private static extern bool AllowSetForegroundWindow(uint pid);
  [DllImport("user32")] private static extern bool GetLastInputInfo(ref LastEvent info);
  [DllImport("user32")] private static extern bool EnumThreadWindows(uint tid, Visitor visit, IntPtr data);
  [DllImport("user32")] private static extern bool EnumChildWindows(IntPtr root, Visitor visit, IntPtr data);
  [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
  [DllImport("user32")] private static extern IntPtr GetWindow(IntPtr hwnd, uint relation);
  [DllImport("user32")] private static extern IntPtr GetParent(IntPtr hwnd);
  [DllImport("user32")] private static extern bool IsWindowEnabled(IntPtr hwnd);
  [DllImport("user32")] private static extern bool IsWindowVisible(IntPtr hwnd);
  [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int size);
  [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
  [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr w, IntPtr l);
  [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr SendMessageTimeout(IntPtr hwnd,
    uint message, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);
}
