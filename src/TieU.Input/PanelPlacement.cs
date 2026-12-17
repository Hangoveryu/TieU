using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace TieU.Input;

public static class PanelPlacement
{
  public static Rectangle GetBounds(FocusTarget? target, double widthDip, double heightDip)
  {
    const uint nearest = 2;
    IntPtr window = target?.Window ?? IntPtr.Zero;
    Rectangle? anchor = target?.Anchor;
    IntPtr display = IntPtr.Zero;
    if (anchor is Rectangle r && r.Width > 0 && r.Height > 0)
    {
      var rect = new Native.Rect { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };
      display = Native.MonitorFromRect(ref rect, nearest);
    }
    if (display == IntPtr.Zero && window != IntPtr.Zero)
      display = Native.MonitorFromWindow(window, nearest);
    if (display == IntPtr.Zero && Native.GetCursorPos(out var point))
      display = Native.MonitorFromPoint(point, nearest);

    var info = new Native.MonitorInfo { Size = Marshal.SizeOf<Native.MonitorInfo>() };
    Rectangle work = Native.GetMonitorInfo(display, ref info) ? info.Work.Bounds :
      new Rectangle(0, 0, Math.Max(1, Native.GetSystemMetrics(0)), Math.Max(1, Native.GetSystemMetrics(1)));
    return Place(anchor, work, widthDip, heightDip, DisplayDpi(window, display, work));
  }

  internal static Rectangle Place(Rectangle? anchor, Rectangle work, double widthDip, double heightDip, uint dpi)
  {
    if (work.Width <= 0 || work.Height <= 0) throw new ArgumentOutOfRangeException(nameof(work));
    if (dpi is < 48 or > 960) dpi = 96;
    int Pixels(double dip, int fallback) => (int)Math.Round(
      (dip > 0 && dip <= 100000 ? dip : fallback) * dpi / 96.0, MidpointRounding.AwayFromZero);
    int gap = Pixels(8, 8);
    int pad = anchor.HasValue ? gap : 2 * gap;
    int mx = Math.Min(pad, (work.Width - 1) / 2);
    int my = Math.Min(pad, (work.Height - 1) / 2);
    int width = Math.Max(1, Math.Min(Pixels(widthDip, 404), work.Width - 2 * mx));
    int height = Math.Max(1, Math.Min(Pixels(heightDip, 536), work.Height - 2 * my));
    int left = work.Left + mx, top = work.Top + my;
    int lastX = work.Right - mx - width, lastY = work.Bottom - my - height;
    if (anchor is not Rectangle r || r.Width <= 0 || r.Height <= 0)
      return new Rectangle(lastX, lastY, width, height);

    // 多屏绝对坐标不参与缩放。拔屏后旧锚点可能落到工作区外，上下界都要约束。
    int x = Math.Max(left, Math.Min(lastX, r.Left));
    long below = (long)r.Top + r.Height + gap, above = (long)r.Top - gap - height;
    int y = below >= top && below <= lastY ? (int)below :
      above >= top && above <= lastY ? (int)above : Math.Max(top, Math.Min(lastY, r.Top));
    return new Rectangle(x, y, width, height);
  }

  private static uint DisplayDpi(IntPtr window, IntPtr monitor, Rectangle work)
  {
    try
    {
      if (window != IntPtr.Zero && Native.MonitorFromWindow(window, 0) == monitor &&
          Native.GetAwarenessFromDpiAwarenessContext(Native.GetWindowDpiAwarenessContext(window)) == 2)
      {
        uint dpi = Native.GetDpiForWindow(window);
        if (dpi != 0) return dpi;
      }

      // 旧式输入程序可能只回报 96 DPI。使用本进程未显示、不可激活的窗口测目标屏。
      IntPtr probe = Native.CreateWindowEx(0x08000080, "STATIC", null, 0x80000000, work.X, work.Y, 1, 1,
        IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
      if (probe == IntPtr.Zero) return 96;
      try { return Native.GetDpiForWindow(probe); }
      finally { Native.DestroyWindow(probe); }
    }
    catch (EntryPointNotFoundException) { return 96; }
  }

  internal static Rectangle? Caret(Native.GuiInfo info)
  {
    if (info.Caret == IntPtr.Zero || info.Cursor.Bottom <= info.Cursor.Top) return null;
    var start = new Point(info.Cursor.Left, info.Cursor.Top);
    var end = new Point(info.Cursor.Right, info.Cursor.Bottom);
    try
    {
      // rcCaret 以原窗口的逻辑坐标计量。先在其上下文映射，再按来源窗口转物理像素。
      IntPtr context = Native.GetWindowDpiAwarenessContext(info.Caret);
      IntPtr previous = Native.SetThreadDpiAwarenessContext(context);
      if (previous == IntPtr.Zero) return null;
      try
      {
        if (!Native.ClientToScreen(info.Caret, ref start) || !Native.ClientToScreen(info.Caret, ref end)) return null;
      }
      finally { Native.SetThreadDpiAwarenessContext(previous); }
      if (Native.GetAwarenessFromDpiAwarenessContext(context) != 2 &&
          (!Native.LogicalToPhysicalPointForPerMonitorDPI(info.Caret, ref start) ||
           !Native.LogicalToPhysicalPointForPerMonitorDPI(info.Caret, ref end))) return null;
    }
    catch (EntryPointNotFoundException) { return null; }

    if (end.Y <= start.Y || end.Y - (long)start.Y > 2048 || Math.Abs(end.X - (long)start.X) > 2048) return null;
    return new Rectangle(start.X, start.Y, Math.Max(1, end.X - start.X), end.Y - start.Y);
  }
}
