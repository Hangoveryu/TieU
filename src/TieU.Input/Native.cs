using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TieU.Input;

internal static class Native
{
  internal const uint ParentRoot = 2;
  internal const uint SendFlags = 0x1 | 0x2 | 0x20; // BLOCK | ABORTIFHUNG | ERRORONEXIT

  [StructLayout(LayoutKind.Sequential)]
  internal struct Rect
  {
    internal int Left, Top, Right, Bottom;
    internal readonly Rectangle Bounds => Rectangle.FromLTRB(Left, Top, Right, Bottom);
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct GuiInfo
  {
    internal int Size;
    internal uint Flags;
    internal IntPtr Active, Focus, Capture, MenuOwner, MoveSize, Caret;
    internal Rect Cursor;

    internal static bool Read(uint thread, out GuiInfo info)
    {
      info = new GuiInfo { Size = Marshal.SizeOf<GuiInfo>() };
      return thread != 0 && GetGUIThreadInfo(thread, ref info);
    }
  }

  [StructLayout(LayoutKind.Sequential)]
  internal struct MonitorInfo
  {
    internal int Size;
    internal Rect Screen, Work;
    internal uint Flags;
  }

  // 构建目标明确限定 x64，布局与 Win32 INPUT 的键盘分支一致。
  [StructLayout(LayoutKind.Explicit, Size = 40)]
  internal struct Key
  {
    [FieldOffset(0)] internal uint Type;
    [FieldOffset(8)] internal ushort VirtualKey;
    [FieldOffset(12)] internal uint Flags;
    internal Key(ushort key, bool up = false) => (Type, VirtualKey, Flags) = (1u, key, up ? 2u : 0u);
  }

  internal delegate void WinEvent(IntPtr hook, uint eventId, IntPtr window, int objectId, int childId, uint origin, uint timestamp);

  [DllImport("kernel32.dll")] internal static extern ulong GetTickCount64();
  [DllImport("kernel32.dll")] internal static extern uint GetCurrentProcessId();
  [DllImport("kernel32.dll")] internal static extern SafeFileHandle OpenProcess(uint access, bool inherit, uint pid);
  [DllImport("kernel32.dll")] internal static extern bool GetProcessTimes(SafeFileHandle handle, out long creation, out long exit, out long kernel, out long user);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] internal static extern bool QueryFullProcessImageName(SafeFileHandle process, uint flags, StringBuilder path, ref int length);
  [DllImport("advapi32.dll")] internal static extern bool OpenProcessToken(SafeFileHandle process, uint access, out SafeFileHandle token);
  [DllImport("advapi32.dll")] internal static extern bool GetTokenInformation(SafeFileHandle token, int kind, IntPtr data, int size, out int needed);
  [DllImport("advapi32.dll")] internal static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);
  [DllImport("advapi32.dll")] internal static extern IntPtr GetSidSubAuthority(IntPtr sid, uint index);
  [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] internal static extern bool SetForegroundWindow(IntPtr window);
  [DllImport("user32.dll")] internal static extern IntPtr GetAncestor(IntPtr window, uint flags);
  [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);
  [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GuiInfo info);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int GetClassName(IntPtr window, StringBuilder name, int capacity);
  [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] internal static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
  [DllImport("user32.dll")] internal static extern bool IsIconic(IntPtr window);
  [DllImport("user32.dll")] internal static extern bool IsWindowVisible(IntPtr window);
  [DllImport("user32.dll")] internal static extern bool IsWindowEnabled(IntPtr window);
  [DllImport("user32.dll")] internal static extern bool GetWindowRect(IntPtr window, out Rect rect);
  [DllImport("user32.dll")] internal static extern bool ClientToScreen(IntPtr window, ref Point point);
  [DllImport("user32.dll")] internal static extern IntPtr GetWindowDpiAwarenessContext(IntPtr window);
  [DllImport("user32.dll")] internal static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
  [DllImport("user32.dll")] internal static extern int GetAwarenessFromDpiAwarenessContext(IntPtr context);
  [DllImport("user32.dll")] internal static extern bool LogicalToPhysicalPointForPerMonitorDPI(IntPtr window, ref Point point);
  [DllImport("user32.dll")] internal static extern uint GetDpiForWindow(IntPtr window);
  [DllImport("user32.dll")] internal static extern bool GetCursorPos(out Point point);
  [DllImport("user32.dll")] internal static extern IntPtr MonitorFromWindow(IntPtr window, uint flags);
  [DllImport("user32.dll")] internal static extern IntPtr MonitorFromPoint(Point point, uint flags);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr CreateWindowEx(uint extendedStyle, string kind, string? name, uint style,
    int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr module, IntPtr parameter);
  [DllImport("user32.dll")] internal static extern bool DestroyWindow(IntPtr window);
  [DllImport("user32.dll")] internal static extern int GetSystemMetrics(int index);
  [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
  [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
  [DllImport("user32.dll")] internal static extern IntPtr GetClipboardOwner();
  [DllImport("user32.dll")] internal static extern IntPtr GetOpenClipboardWindow();
  [DllImport("user32.dll")] internal static extern bool OpenClipboard(IntPtr owner);
  [DllImport("user32.dll")] internal static extern bool CloseClipboard();
  [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW")] internal static extern IntPtr SendMessageTimeout(
    IntPtr window, uint message, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out UIntPtr result);
  [DllImport("user32.dll")] internal static extern uint SendInput(uint count, [In] Key[] keys, int itemSize);
  [DllImport("user32.dll")] internal static extern IntPtr SetWinEventHook(uint first, uint last, IntPtr module,
    WinEvent callback, uint pid, uint thread, uint flags);
  [DllImport("user32.dll")] internal static extern bool UnhookWinEvent(IntPtr hook);
}
