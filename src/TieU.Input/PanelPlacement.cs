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
    if (anchor is Rectangle r && Valid(r))
    {
      var rect = new Native.Rect { Left = r.Left, Top = r.Top, Right = r.Right, Bottom = r.Bottom };
      // 旧屏已拔除时，优先跟随系统重新安置的窗口，不能让旧坐标吸附到无关的邻屏。
      display = Native.MonitorFromRect(ref rect, 0);
    }
    if (display == IntPtr.Zero) anchor = null;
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
    if (!Valid(work)) throw new ArgumentOutOfRangeException(nameof(work));
    if (anchor is Rectangle input && (!Valid(input) || !work.IntersectsWith(input))) anchor = null;
    if (dpi is < 48 or > 960) dpi = 96;
    int Pixels(double dip, int fallback) => (int)Math.Round(
      (dip > 0 && dip <= 100000 ? dip : fallback) * dpi / 96.0, MidpointRounding.AwayFromZero);
    int gap = Pixels(8, 8);
    int pad = anchor.HasValue ? gap : 2 * gap;
    int mx = Math.Min(pad, (work.Width - 1) / 2);
    int my = Math.Min(pad, (work.Height - 1) / 2);
    int width = Math.Max(1, Math.Min(Pixels(widthDip, 404), work.Width - 2 * mx));
    int height = Math.Max(1, Math.Min(Pixels(heightDip, 536), work.Height - 2 * my));
    int minX = work.Left + mx, minY = work.Top + my;
    int maxX = work.Right - mx - width, maxY = work.Bottom - my - height;
    if (anchor is not Rectangle r)
      return new Rectangle(maxX, maxY, width, height);

    // 屏幕绝对坐标不缩放。四边的余量均已扣除面板尺寸，包含光标间距和外侧留白。
    int x = Math.Max(minX, Math.Min(maxX, r.Left));
    int y = Math.Max(minY, Math.Min(maxY, r.Top));
    long below = (long)work.Bottom - r.Bottom - height, above = (long)r.Top - work.Top - height;
    long right = (long)work.Right - r.Right - width, left = (long)r.Left - work.Left - width;
    if (below >= gap + my) return new Rectangle(x, r.Bottom + gap, width, height);
    if (above >= gap + my) return new Rectangle(x, r.Top - gap - height, width, height);
    if (right >= gap + mx) return new Rectangle(r.Right + gap, y, width, height);
    if (left >= gap + mx) return new Rectangle(r.Left - gap - width, y, width, height);

    // 放得下面板却留不满间距时，选余量最大的一边，将空间分给光标和工作区边界。
    long room = Math.Max(Math.Max(below, above), Math.Max(right, left));
    if (room >= 0)
    {
      int space = (int)((room + 1) / 2);
      if (room == below) return new Rectangle(x, r.Bottom + space, width, height);
      if (room == above) return new Rectangle(x, r.Top - space - height, width, height);
      if (room == right) return new Rectangle(r.Right + space, y, width, height);
      return new Rectangle(r.Left - space - width, y, width, height);
    }

    // 矩形相交面积为两轴重叠长度的乘积。每轴的最小值在可移动区间端点取得。
    return new Rectangle(
      LeastOverlap(x, work.Left, work.Right - width, width, r.Left, r.Right),
      LeastOverlap(y, work.Top, work.Bottom - height, height, r.Top, r.Bottom),
      width, height);
  }

  private static bool Valid(Rectangle area) => area.Width > 0 && area.Height > 0 &&
    (long)area.Left + area.Width <= int.MaxValue && (long)area.Top + area.Height <= int.MaxValue;

  private static int LeastOverlap(int preferred, int first, int last, int size, int start, int end)
  {
    long Overlap(int p) => Math.Max(0L, Math.Min((long)p + size, end) - Math.Max(p, start));
    long a = Overlap(first), b = Overlap(last);
    if (Overlap(preferred) <= Math.Min(a, b)) return preferred;
    return a <= b ? first : last;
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
