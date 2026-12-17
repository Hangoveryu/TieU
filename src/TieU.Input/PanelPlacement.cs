using System;
using System.Drawing;
using System.Runtime.InteropServices;

namespace TieU.Input;

public static class PanelPlacement
{
  public static Point? CapturePointer() => Native.GetCursorPos(out var point) ? point : null;

  public static Rectangle GetBounds(Point? pointer, double widthDip, double heightDip, IntPtr panel)
  {
    const uint nearest = 2;
    // 指针和输入焦点可能分处不同显示器。只有无法获取指针时才退回面板所在屏。
    IntPtr display = pointer is Point point
      ? Native.MonitorFromPoint(point, nearest)
      : Native.MonitorFromWindow(panel, nearest);
    var info = new Native.MonitorInfo { Size = Marshal.SizeOf<Native.MonitorInfo>() };
    Rectangle work = Native.GetMonitorInfo(display, ref info) ? info.Work.Bounds :
      new Rectangle(0, 0, Math.Max(1, Native.GetSystemMetrics(0)), Math.Max(1, Native.GetSystemMetrics(1)));
    return Place(pointer, work, widthDip, heightDip, DisplayDpi(panel, display, work));
  }

  internal static Rectangle Place(Point? pointer, Rectangle work, double widthDip, double heightDip, uint dpi)
  {
    if (work.Width <= 0 || work.Height <= 0 || (long)work.Left + work.Width > int.MaxValue ||
        (long)work.Top + work.Height > int.MaxValue) throw new ArgumentOutOfRangeException(nameof(work));
    if (dpi is < 48 or > 960) dpi = 96;
    int Pixels(double dip, int fallback) => (int)Math.Round(
      (dip > 0 && dip <= 100000 ? dip : fallback) * dpi / 96.0, MidpointRounding.AwayFromZero);
    int gap = Pixels(12, 12);
    int pad = pointer.HasValue ? Pixels(8, 8) : Pixels(16, 16);
    int mx = Math.Min(pad, (work.Width - 1) / 2);
    int my = Math.Min(pad, (work.Height - 1) / 2);
    int width = Math.Max(1, Math.Min(Pixels(widthDip, 414), work.Width - 2 * mx));
    int height = Math.Max(1, Math.Min(Pixels(heightDip, 544), work.Height - 2 * my));
    if (pointer is not Point cursor)
      return new Rectangle(work.Right - mx - width, work.Bottom - my - height, width, height);

    // 仅尺寸和间距随 DPI 缩放。托盘附近的指针可能在任务栏上，先投影到工作区。
    int Coordinate(int point, int first, int end, int size, int margin)
    {
      int p = Math.Max(first, Math.Min(point, end - 1));
      int after = end - p - size, before = p - first - size;
      if (after >= gap + margin) return p + gap;
      if (before >= gap + margin) return p - gap - size;

      // 两侧都不够宽时平分剩余空间。右、下边界不包含在矩形内，紧贴也能避让。
      if (after >= before && after > 0) return p + (after + 1) / 2;
      if (before >= 0) return p - size - (before + 1) / 2;
      return after >= before ? end - size - margin : first + margin;
    }

    return new Rectangle(
      Coordinate(cursor.X, work.Left, work.Right, width, mx),
      Coordinate(cursor.Y, work.Top, work.Bottom, height, my), width, height);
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

      // 面板仍在另一块屏幕上时，用不可激活的隐藏窗口测指针所在屏的 DPI。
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
