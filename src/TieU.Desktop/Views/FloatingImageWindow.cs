using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TieU.Desktop.Themes;
using Rectangle = System.Drawing.Rectangle;
using Screen = System.Windows.Forms.Screen;

namespace TieU.Desktop.Views;

internal partial class FloatingImageWindow : Window
{
  private const int MaxSide = 2048;
  private const int MaxWindows = 6;
  private const int MaxPixels = 12 * 1024 * 1024;
  private static readonly List<FloatingImageWindow> OpenImages = new();
  private readonly int _width, _height;
  private Point? _press;

  [DllImport("user32.dll", SetLastError = true)]
  private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);

  // Decode on the worker thread. TransformedBitmap alone would retain its full-size source.
  internal static BitmapSource Prepare(BitmapSource source, int maxSide = MaxSide)
  {
    int w = source.PixelWidth, h = source.PixelHeight;
    double scale = (double)maxSide / Math.Max(w, h);
    if (scale >= 1 && source.IsFrozen) return source;
    if (scale < 1)
    {
      var transform = new ScaleTransform(Math.Max(1, Math.Round(w * scale)) / w,
        Math.Max(1, Math.Round(h * scale)) / h);
      source = new TransformedBitmap(source, transform);
    }
    var copy = new WriteableBitmap(source);
    copy.Freeze();
    return copy;
  }

  internal static bool ShowImage(BitmapSource image, Window anchor)
  {
    anchor.VerifyAccess();
    if (OpenImages.Count >= MaxWindows || Math.Max(image.PixelWidth, image.PixelHeight) > MaxSide ||
        OpenImages.Sum(window => window._width * window._height) + image.PixelWidth * image.PixelHeight > MaxPixels)
      return false;

    // No owner. A reference image stays in place when the clipboard panel auto-hides.
    var window = new FloatingImageWindow(image);
    try
    {
      Rectangle work = Screen.FromHandle(new WindowInteropHelper(anchor).Handle).WorkingArea;
      double dpi = VisualTreeHelper.GetDpi(anchor).DpiScaleX;
      Rectangle panel = BoundsOf(anchor);
      var size = window.SizeFor(work, dpi, 0);
      int gap = (int)Math.Round(12 * dpi);
      int step = OpenImages.Count * 2 * gap;
      bool right = work.Right - panel.Right >= panel.Left - work.Left;
      int x = right ? panel.Right + gap + step : panel.Left - gap - size.Width - step;
      var bounds = Constrain(work, new Rectangle(x, panel.Top + step, size.Width, size.Height));
      if (!window.Place(bounds)) throw new Win32Exception();
      OpenImages.Add(window);
      window.Show();
      return true;
    }
    catch
    {
      window.Close();
      throw;
    }
  }

  internal static void CloseAll()
  {
    foreach (var window in OpenImages.ToArray()) window.Close();
  }

  private FloatingImageWindow(BitmapSource image)
  {
    InitializeComponent();
    _width = image.PixelWidth;
    _height = image.PixelHeight;
    Picture.Source = image;
    var menu = ContextMenu = new ContextMenu();
    void Add(string label, string glyph, string shortcut, Action action)
    {
      var option = new MenuItem { Header = label, InputGestureText = shortcut,
        Icon = new Glyph { Kind = glyph, Width = 17, Height = 17 } };
      option.Click += (_, _) => action();
      menu.Items.Add(option);
    }
    Add("还原大小", "ArrowFit", "Ctrl+0", () => Zoom(0));
    menu.Items.Add(new Separator());
    foreach (int percent in new[] { 100, 75, 50 })
    {
      var option = new MenuItem { Header = $"不透明度 {percent}%", Tag = percent };
      option.Click += (_, _) => SetOpacity(percent);
      menu.Items.Add(option);
    }
    SetOpacity(100);
    menu.Items.Add(new Separator());
    Add("关闭贴图", "Dismiss", "Esc", Close);
  }

  private void SetOpacity(int percent)
  {
    Frame.Opacity = percent / 100.0;
    foreach (var option in ContextMenu.Items.OfType<MenuItem>())
      if (option.Tag is int value)
        option.Icon = value == percent ? new Glyph { Kind = "Checkmark", Width = 17, Height = 17 } : null;
  }

  protected override void OnClosed(EventArgs e)
  {
    OpenImages.Remove(this);
    ContextMenu.IsOpen = false;
    Picture.Source = null;
    base.OnClosed(e);
  }

  private void Dismiss(object sender, RoutedEventArgs e) => Close();

  private void KeyPressed(object sender, KeyEventArgs e)
  {
    if (e.Key == Key.Escape) Close();
    else if (Keyboard.Modifiers == ModifierKeys.Control && e.Key is Key.D0 or Key.NumPad0) Zoom(0);
    else if (e.Key is Key.Add or Key.OemPlus) Zoom(1.2);
    else if (e.Key is Key.Subtract or Key.OemMinus) Zoom(1 / 1.2);
    else return;
    e.Handled = true;
  }

  private void PressImage(object sender, MouseButtonEventArgs e)
  {
    e.Handled = true;
    if (e.ClickCount == 2) Close();
    else if (CaptureMouse()) _press = e.GetPosition(this);
  }

  protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
  {
    if (_press != null) ReleaseMouseCapture();
    base.OnMouseLeftButtonUp(e);
  }

  protected override void OnLostMouseCapture(MouseEventArgs e)
  {
    _press = null;
    base.OnLostMouseCapture(e);
  }

  protected override void OnMouseMove(MouseEventArgs e)
  {
    base.OnMouseMove(e);
    if (_press is not Point start) return;
    if (e.LeftButton != MouseButtonState.Pressed) { ReleaseMouseCapture(); return; }
    Vector moved = e.GetPosition(this) - start;
    if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance &&
        Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
    ReleaseMouseCapture();
    try { DragMove(); }
    catch (InvalidOperationException) { /* Released while activating or closed on lock. */ }
    if (IsVisible) Zoom(1);
  }

  private void Wheel(object sender, MouseWheelEventArgs e)
  {
    if (e.Delta == 0) return;
    var cursor = e.GetPosition(this);
    Zoom(e.Delta > 0 ? 1.2 : 1 / 1.2, cursor.X / ActualWidth, cursor.Y / ActualHeight);
    e.Handled = true;
  }

  private void Zoom(double factor, double fx = .5, double fy = .5)
  {
    if (!IsVisible || ActualWidth <= 0 || ActualHeight <= 0) return;
    var work = Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
    double dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
    var previous = BoundsOf(this);
    double scale = Math.Min((previous.Width - 2 * dpi) / _width, (previous.Height - 2 * dpi) / _height);
    var size = SizeFor(work, dpi, factor * scale);
    int x = previous.Left + (int)Math.Round((previous.Width - size.Width) * fx);
    int y = previous.Top + (int)Math.Round((previous.Height - size.Height) * fy);
    // A display may disappear during the native move loop. A failed resize keeps the old bounds.
    _ = Place(Constrain(work, new Rectangle(x, y, size.Width, size.Height)));
  }

  // Use physical pixels throughout positioning, including monitors left of the primary display.
  private System.Drawing.Size SizeFor(Rectangle work, double dpi, double scale)
  {
    double fit = Math.Min((work.Width - 2 * dpi) / _width, (work.Height - 2 * dpi) / _height);
    if (scale <= 0) scale = Math.Min(1, fit * .45);
    scale = Math.Min(scale, Math.Min(fit, (double)MaxSide / Math.Max(_width, _height)));
    int Side(int pixels) => (int)Math.Round(Math.Max(52 * dpi, pixels * scale + 2 * dpi));
    return new System.Drawing.Size(Side(_width), Side(_height));
  }

  internal static Rectangle Constrain(Rectangle work, Rectangle bounds)
  {
    int width = Math.Min(work.Width, bounds.Width), height = Math.Min(work.Height, bounds.Height);
    int x = Math.Max(work.Left, Math.Min(work.Right - width, bounds.X));
    int y = Math.Max(work.Top, Math.Min(work.Bottom - height, bounds.Y));
    return new Rectangle(x, y, width, height);
  }

  private static Rectangle BoundsOf(Window window)
  {
    var start = window.PointToScreen(new Point());
    var end = window.PointToScreen(new Point(window.ActualWidth, window.ActualHeight));
    return new Rectangle((int)start.X, (int)start.Y, (int)(end.X - start.X), (int)(end.Y - start.Y));
  }

  private bool Place(Rectangle bounds)
  {
    IntPtr handle = new WindowInteropHelper(this).EnsureHandle();
    const uint noActivationOrZOrder = 0x0014;
    return SetWindowPos(handle, IntPtr.Zero, bounds.X, bounds.Y, bounds.Width, bounds.Height, noActivationOrZOrder);
  }
}
