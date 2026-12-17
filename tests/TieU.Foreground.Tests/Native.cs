using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;

namespace TieU.ForegroundLab;

internal static class Native
{
  internal const string Session = "TIEU_FOREGROUND_SESSION";

  internal static bool OwnedBy(IntPtr window, uint pid) =>
    window != IntPtr.Zero && pid != 0 && GetWindowThreadProcessId(window, out uint actual) != 0 && actual == pid;

  internal static bool IsPanel(IntPtr window, uint pid, string key) =>
    OwnedBy(window, pid) && GetProp(window, key) == window;

  internal static bool EditorClass(IntPtr control, bool rich)
  {
    var buffer = new StringBuilder(256);
    if (GetClassName(control, buffer, buffer.Capacity) == 0) return false;
    string name = buffer.ToString();
    bool Matches(string type) => name.Equals(type, StringComparison.OrdinalIgnoreCase) ||
      name.StartsWith("WindowsForms10." + type + ".", StringComparison.OrdinalIgnoreCase);
    return rich ? Matches("RichEdit50W") || Matches("RichEdit20W") : Matches("Edit");
  }

  internal static bool Focused(IntPtr root, IntPtr control, uint pid)
  {
    uint tid = GetWindowThreadProcessId(root, out uint other);
    var gui = new Gui { Size = Marshal.SizeOf<Gui>() };
    return tid != 0 && pid == other && GetForegroundWindow() == root && OwnedBy(control, pid) &&
      GetAncestor(control, 2) == root && GetGUIThreadInfo(tid, ref gui) &&
      gui.Active == root && gui.Focus == control;
  }

  internal static bool AtCaret(IntPtr control, Rectangle anchor)
  {
    uint tid = GetWindowThreadProcessId(control, out _);
    var gui = new Gui { Size = Marshal.SizeOf<Gui>() };
    if (tid == 0 || !GetGUIThreadInfo(tid, ref gui) || gui.Caret != control || gui.Focus != control) return false;
    var point = new Point(gui.Cursor.Left, gui.Cursor.Top);
    return ClientToScreen(control, ref point) && point == anchor.Location &&
      gui.Cursor.Bottom - gui.Cursor.Top == anchor.Height && anchor.Width > 0;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct Rect { public int Left, Top, Right, Bottom; }

  [StructLayout(LayoutKind.Sequential)]
  private struct Gui
  {
    public int Size, Flags;
    public IntPtr Active, Focus, Capture, Menu, Move, Caret;
    public Rect Cursor;
  }

  internal delegate void WinEvent(IntPtr hook, uint type, IntPtr hwnd, int obj, int child, uint thread, uint time);
  [DllImport("user32")] internal static extern IntPtr SetWinEventHook(uint low, uint high, IntPtr module,
    WinEvent callback, uint pid, uint thread, uint flags);
  [DllImport("user32")] internal static extern bool UnhookWinEvent(IntPtr hook);
  [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int size);
  [DllImport("user32", CharSet = CharSet.Unicode)] internal static extern bool SetProp(IntPtr hwnd, string key, IntPtr value);
  [DllImport("user32", CharSet = CharSet.Unicode)] internal static extern IntPtr RemoveProp(IntPtr hwnd, string key);
  [DllImport("user32", CharSet = CharSet.Unicode)] private static extern IntPtr GetProp(IntPtr hwnd, string key);
  [DllImport("user32", CharSet = CharSet.Unicode)] internal static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr w, IntPtr l);
  [DllImport("user32")] internal static extern bool IsZoomed(IntPtr hwnd);
  [DllImport("user32")] internal static extern IntPtr GetForegroundWindow();
  [DllImport("user32")] internal static extern bool SetForegroundWindow(IntPtr hwnd);
  [DllImport("user32")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
  [DllImport("user32")] private static extern bool GetGUIThreadInfo(uint tid, ref Gui info);
  [DllImport("user32")] private static extern bool ClientToScreen(IntPtr hwnd, ref Point point);
  [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
  [DllImport("kernel32")] internal static extern uint GetCurrentProcessId();
}
