using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Views;
using Rectangle = System.Drawing.Rectangle;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  private static async Task FloatingImages(MainWindow panel)
  {
    static FloatingImageWindow[] Windows() =>
      Application.Current.Windows.OfType<FloatingImageWindow>().ToArray();

    uint before = ClipboardWriter.CurrentSequence;
    var work = new Rectangle(-1600, -120, 1600, 860);
    Check(FloatingImageWindow.Constrain(work, new Rectangle(-40, 690, 260, 180)) ==
      new Rectangle(-260, 560, 260, 180), "floating bounds on left-hand display");
    Check(FloatingImageWindow.Constrain(work, new Rectangle(0, 0, 1800, 1200)) == work,
      "floating bounds fit smaller display");
    await Task.Run(() =>
    {
      var wide = new WriteableBitmap(4096, 1, 96, 96, PixelFormats.Bgra32, null);
      wide.Freeze();
      var prepared = FloatingImageWindow.Prepare(wide);
      Check(prepared.IsFrozen && prepared.PixelWidth == 2048 && prepared.PixelHeight == 1 &&
        prepared is WriteableBitmap, "detached, bounded floating preview of very wide image");
    });

    var bitmap = ImageCodec.Decode(File.ReadAllBytes(@"assets\tieu-2\icon-256.png"));
    Check(ReferenceEquals(FloatingImageWindow.Prepare(bitmap), bitmap), "reuse small frozen bitmap");
    async Task<FloatingImageWindow> FromMenu(bool keepPanel)
    {
      await Until(() => panel.History.Items.OfType<ClipRow>().Any(row => row.IsImage), "image row loaded");
      var row = panel.History.Items.OfType<ClipRow>().Single(item => item.IsImage);
      panel.History.SelectedIndex = row.Index;
      panel.History.ScrollIntoView(row);
      await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
      KeyPress(panel, Key.Apps);
      var menu = panel.CurrentMenu ?? throw new InvalidOperationException("image menu unavailable");
      var show = menu.Items.OfType<MenuItem>().Single(item => item.Header as string == "贴到桌面");
      menu.IsOpen = false;
      show.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
      await Until(() => Windows().Length == 1 && panel.IsVisible == keepPanel,
        "show image from row and honor panel pin");
      await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
      return Windows().Single();
    }
    try
    {
      var image = await FromMenu(false);
      Check(image.IsVisible && image.Topmost && !image.ShowInTaskbar && !image.ShowActivated &&
        image.Owner == null && image.Picture.Source is BitmapSource { PixelWidth: 256, PixelHeight: 256 },
        "non-activating, unowned and on top");
      Check(image.IsVisible && !panel.IsVisible, "reference image persists after the panel is hidden");
      double width = image.ActualWidth;
      Check(width > 30 && Math.Abs(width - image.ActualHeight) < 2, "aspect ratio of square reference");
      var snapshot = new RenderTargetBitmap((int)width, (int)image.ActualHeight, 96, 96, PixelFormats.Pbgra32);
      snapshot.Render(image.Frame);
      var encoder = new PngBitmapEncoder();
      encoder.Frames.Add(BitmapFrame.Create(snapshot));
      using (var stream = File.Create(Path.Combine(Folder, "floating-image.png"))) encoder.Save(stream);
      void Menu(string header) => image.ContextMenu.Items.OfType<MenuItem>()
        .Single(item => item.Header as string == header).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

      image.RaiseEvent(new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
        { RoutedEvent = Mouse.MouseWheelEvent });
      await Until(() => image.ActualWidth < width, "wheel zoom out");
      Menu("还原大小");
      await Until(() => Math.Abs(image.ActualWidth - width) < 2, "reset floating zoom");
      Menu("不透明度 75%");
      Check(image.Frame.Opacity == .75, "adjust floating opacity");
      Menu("不透明度 100%");
      Check(image.Frame.Opacity == 1, "restore floating opacity");
      var escape = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(image),
        Environment.TickCount, Key.Escape) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
      image.RaiseEvent(escape);
      Check(escape.Handled && Windows().Length == 0 && image.Picture.Source == null, "Esc releases image");

      await panel.OpenAsync(false);
      await Click(panel.Fix);
      image = await FromMenu(true);
      Menu("关闭贴图");
      Check(image.Picture.Source == null && panel.IsVisible && panel.Topmost && !Windows().Any(),
        "closing a reference image keeps pinned panel available");
      await Click(panel.Fix);
      panel.Conceal();
      await panel.OpenAsync(false);
      await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
      for (int i = 0; i < 6; i++) Check(FloatingImageWindow.ShowImage(bitmap, panel), "several floating images");
      Check(!FloatingImageWindow.ShowImage(bitmap, panel) && Windows().Length == 6, "floating count limit");
      FloatingImageWindow.CloseAll();
      var large = new WriteableBitmap(2048, 2048, 96, 96, PixelFormats.Gray8, null);
      large.Freeze();
      for (int i = 0; i < 3; i++) Check(FloatingImageWindow.ShowImage(large, panel), "pixel budget");
      Check(!FloatingImageWindow.ShowImage(bitmap, panel), "refuse image beyond pixel budget");
    }
    finally { FloatingImageWindow.CloseAll(); }
    Check(!Windows().Any() && panel.IsVisible && ClipboardWriter.CurrentSequence == before,
      "close all floating images without touching the clipboard");
    Log.WriteLine("PASS reference images, sizing, wheel, opacity, privacy teardown, count and pixel budgets");
  }
}
