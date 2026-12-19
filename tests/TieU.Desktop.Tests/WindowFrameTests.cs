using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  [StructLayout(LayoutKind.Sequential)]
  private struct WindowRect { public int Left, Top, Right, Bottom; }

  [DllImport("user32")] private static extern bool GetWindowRect(IntPtr window, out WindowRect rect);
  [DllImport("user32")] private static extern int GetWindowRgn(IntPtr window, IntPtr region);
  [DllImport("gdi32")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
  [DllImport("gdi32")] private static extern bool PtInRegion(IntPtr region, int x, int y);
  [DllImport("gdi32")] private static extern bool DeleteObject(IntPtr handle);
  [DllImport("user32")] private static extern IntPtr SendMessageW(IntPtr window, int message, IntPtr w, IntPtr l);

  private static void CheckWindowRegion(MainWindow panel)
  {
    var window = new WindowInteropHelper(panel).Handle;
    Check(GetWindowRect(window, out var rect), "read native frame");
    int w = rect.Right - rect.Left, h = rect.Bottom - rect.Top;
    double dpi = VisualTreeHelper.GetDpi(panel).DpiScaleX;
    Check(panel.WindowFrame.CornerRadius == new CornerRadius(12) &&
      panel.WindowFrame.BorderThickness == new Thickness(1), "12 DIP corners and 1 DIP outline");
    Check(Math.Abs(panel.WindowFrame.ActualWidth * dpi - w) <= 1 &&
      Math.Abs(panel.WindowFrame.ActualHeight * dpi - h) <= 1, "native and WPF frame sizes agree");
    var region = CreateRectRgn(0, 0, 0, 0);
    Check(region != IntPtr.Zero, "allocate window region");
    try
    {
      bool Inside(int x, int y) => PtInRegion(region, x, y);
      Check(GetWindowRgn(window, region) == 3, "rounded native region " + w + "x" + h); // COMPLEXREGION
      Check(!Inside(0, 0) && !Inside(w - 1, 0) && !Inside(0, h - 1) && !Inside(w - 1, h - 1),
        "four native corners excluded");
      int inset = 0;
      while (inset < w / 2 && !Inside(inset, 0)) inset++;
      Check(inset >= 8 * dpi && inset <= 12 * dpi, "native curve follows outline, inset " + inset);
      Log.WriteLine($"native top edge starts at {inset}px");
      Check(Inside(0, h / 2) && Inside(w - 1, h / 2) && Inside(w / 2, 0) && Inside(w / 2, h - 1) &&
        Inside(w / 2, h / 2) && !Inside(w + 1, h / 2) && !Inside(w / 2, h + 1), "region fits resized window");

      // WM_NCHITTEST expects signed screen coordinates, unlike PtInRegion. Stay
      // inside the arc as well as the 5-DIP resize band, without moving the mouse.
      void Hit(int x, int y, int expected)
      {
        var point = new IntPtr(((rect.Top + y) << 16) | ((rect.Left + x) & 0xffff));
        int actual = SendMessageW(window, 0x84, IntPtr.Zero, point).ToInt32();
        Check(Inside(x, y) && actual == expected, $"hit at {x},{y} expected {expected}, got {actual}");
      }
      int d = (int)Math.Ceiling(5 * dpi) - 1;
      int right = w - 1 - d, bottom = h - 1 - d;
      Hit(d, h / 2, 10); Hit(right, h / 2, 11); // HTLEFT, HTRIGHT
      Hit(w / 2, d, 12); Hit(d, d, 13); Hit(right, d, 14); // HTTOP, HTTOPLEFT, HTTOPRIGHT
      Hit(w / 2, bottom, 15); Hit(d, bottom, 16); Hit(right, bottom, 17); // bottom edge and corners
      int grip = (int)Math.Round(7 * dpi);
      Hit(grip, grip, 13); Hit(w - 1 - grip, grip, 14);
      Hit(grip, h - 1 - grip, 16); Hit(w - 1 - grip, h - 1 - grip, 17);
      Hit(w / 2, h / 2, 1); // HTCLIENT
      // The WPF title bar handles dragging in client space.
      Hit(w / 3, (int)(20 * dpi), 1);
      var target = panel.InputHitTest(new Point(panel.ActualWidth / 3, 20)) as Visual;
      Check(target != null && (target == panel.TitleBar || panel.TitleBar.IsAncestorOf(target)), "title hit passes through frame");
      Log.WriteLine($"PASS native rounded region and resize hits {w}x{h} at {dpi:0.##}x");
    }
    finally { DeleteObject(region); }
  }

  private static void CheckFramePixels(MainWindow panel, BitmapSource bitmap, string label, double scale)
  {
    var pixel = new byte[4];
    Color Sample(int x, int y)
    {
      bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
      return Color.FromArgb(pixel[3], pixel[2], pixel[1], pixel[0]);
    }
    // Sample just inside the border's layout box, where a square child would
    // paint over an otherwise transparent corner.
    int edge = (int)(1.5 * scale), w = bitmap.PixelWidth - 1, h = bitmap.PixelHeight - 1;
    Check(Sample(edge, edge).A == 0 && Sample(w - edge, edge).A == 0 &&
      Sample(edge, h - edge).A == 0 && Sample(w - edge, h - edge).A == 0, "transparent arcs " + label);
    int x = (int)(7 * scale), y = (int)(6 * scale);
    var top = ((SolidColorBrush)panel.FindResource("Chrome")).Color;
    bool footer = panel.Library.IsVisible || panel.Preview.IsVisible;
    var bottom = ((SolidColorBrush)panel.FindResource(footer ? "Subtle" : "Paper")).Color;
    Check(Sample(x, y) == top && Sample(w - x, y) == top, "title fills inner arc " + label);
    Check(Sample(x, h - y) == bottom && Sample(w - (int)(11 * scale), h - y) == bottom,
      "footer fills inner arc " + label);
  }
}
