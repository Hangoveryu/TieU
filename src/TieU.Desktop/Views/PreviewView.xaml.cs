using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Storage;

namespace TieU.Desktop.Views;

public partial class PreviewView : UserControl
{
  private MainWindow _parent = null!;
  private ClipItem? _item;
  private string _original = "";
  private bool _isImage;
  internal bool IsImage => _isImage;
  private bool _fit = true;
  private double _scale = 1;
  private int _version;

  public PreviewView() => InitializeComponent();
  internal void Setup(MainWindow parent) => _parent = parent;

  internal void SetTarget(bool paste, string target, bool textOnly, bool windowOnly)
  {
    Place.Text = paste ? target : textOnly ? "原输入框只接受文字" : "仅写入剪贴板";
    Default.Content = windowOnly ? "粘贴" : paste ? "回贴" : "复制";
    Copy.Visibility = paste ? Visibility.Visible : Visibility.Collapsed;
  }

  internal async Task OpenAsync(ClipItem item)
  {
    Clear();
    _item = item;
    int version = _version;
    string application = ClipRow.DisplayName(item.Source);
    string date = DateTimeOffset.FromUnixTimeMilliseconds(item.CreatedAt).ToLocalTime().ToString("MM-dd HH:mm");
    string detail = item.Kind == ClipKind.Image ? $"{item.Width} × {item.Height}" : date;
    Details.Text = string.Join("  ·  ", new[] { application, detail, ClipRow.FormatBytes(item.ByteCount) }
      .Where(x => x.Length != 0));
    if (item.Png == null)
    {
      SetText(item.Text ?? "", item.Kind == ClipKind.Link ? "Link" : "DocumentText");
      return;
    }
    _isImage = true;
    Kind.Kind = "Image";
    Editor.Visibility = TextActions.Visibility = Visibility.Collapsed;
    CanvasBox.Visibility = ImageActions.Visibility = Visibility.Visible;
    SaveButton.IsEnabled = Default.IsEnabled = Copy.IsEnabled = false;
    var bitmap = await Task.Run(() => ImageCodec.Decode(item.Png));
    if (version != _version) return;
    Picture.Source = bitmap;
    _fit = true;
    Resize();
    Scroller.Focus();
    SaveButton.IsEnabled = Default.IsEnabled = Copy.IsEnabled = true;
  }

  internal void OpenMerged(string text, int count)
  {
    Clear();
    Details.Text = $"按选择顺序合并 {count} 条，每条之间换行";
    SetText(text, "DocumentMultiple");
  }

  private void SetText(string text, string icon)
  {
    _isImage = false;
    Kind.Kind = icon;
    Editor.Visibility = TextActions.Visibility = Visibility.Visible;
    CanvasBox.Visibility = ImageActions.Visibility = Visibility.Collapsed;
    _original = text;
    Editor.IsUndoEnabled = false;
    Editor.Text = text;
    Editor.CaretIndex = 0;
    Editor.ScrollToHome();
    Editor.IsUndoEnabled = true;
    TextState();
    // An editor revealed for the first time cannot take keyboard focus until arranged.
    if (!Editor.Focus()) { Editor.UpdateLayout(); Editor.Focus(); }
  }

  private void TextState()
  {
    Revert.IsEnabled = Editor.Text != _original;
    Stats.Text = $"{Editor.Text.Length:N0} 字符 · 修改不影响原记录";
    Default.IsEnabled = Copy.IsEnabled = Editor.Text.Length > 0;
  }

  internal void Clear()
  {
    _version++;
    _isImage = false;
    _item = null;
    Picture.Source = null;
    _original = "";
    Editor.IsUndoEnabled = false;
    Editor.Clear();
    Scroller.ScrollToHome();
  }

  private void TextEdited(object sender, TextChangedEventArgs e)
  {
    _parent?.CancelSubmission();
    if (Stats != null) TextState();
  }

  private void Reset(object sender, RoutedEventArgs e) => SetText(_original, Kind.Kind);
  private void Go(object sender, RoutedEventArgs e) => Submit(false);
  private void CopyOnly(object sender, RoutedEventArgs e) => Submit(true);

  internal void Submit(bool copyOnly)
  {
    if (!Default.IsEnabled) return;
    _ = _parent.CommitAsync(_item?.Id ?? 0, copyOnly, _isImage ? null : Editor.Text);
  }

  private void Resize(double? scale = null, Point? pointer = null)
  {
    if (Picture.Source is not BitmapSource bitmap) return;
    var dpi = VisualTreeHelper.GetDpi(Picture);
    double width = bitmap.PixelWidth / dpi.DpiScaleX;
    double height = bitmap.PixelHeight / dpi.DpiScaleY;
    double x = pointer?.X ?? Scroller.ViewportWidth / 2, y = pointer?.Y ?? Scroller.ViewportHeight / 2;
    // The image is centered until larger than the viewport. Save the point in
    // image coordinates so a zoom crossing that threshold keeps the same detail.
    static double Ratio(double origin, double offset, double view, double image) =>
      image > 0 ? Math.Max(0, Math.Min(1, (offset + origin - Math.Max(0, view - image) / 2) / image)) : .5;
    double left = Ratio(x, Scroller.HorizontalOffset, Scroller.ViewportWidth, Picture.Width);
    double top = Ratio(y, Scroller.VerticalOffset, Scroller.ViewportHeight, Picture.Height);
    _fit = !scale.HasValue;
    double fit = Math.Min(Math.Max(1, Scroller.ActualWidth - 3) / width,
                          Math.Max(1, Scroller.ActualHeight - 3) / height);
    double minimum = Math.Min(.05, fit);
    _scale = scale.HasValue ? Math.Max(minimum, Math.Min(8, scale.Value)) : Math.Min(1, fit);
    Picture.Width = Math.Max(1, width * _scale);
    Picture.Height = Math.Max(1, height * _scale);
    Larger.IsEnabled = _scale < 8;
    Smaller.IsEnabled = _scale > minimum;
    Percent.Content = _scale.ToString("0%");
    if (_fit) { Scroller.ScrollToHome(); return; }
    Scroller.UpdateLayout();
    Scroller.ScrollToHorizontalOffset(left * Picture.Width - (pointer?.X ?? Scroller.ViewportWidth / 2));
    Scroller.ScrollToVerticalOffset(top * Picture.Height - (pointer?.Y ?? Scroller.ViewportHeight / 2));
  }

  protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
  {
    base.OnDpiChanged(oldDpi, newDpi);
    if (_isImage) Resize(_fit ? null : _scale);
  }

  internal bool HandleZoom(Key key)
  {
    if (!_isImage || Picture.Source == null) return false;
    switch (key)
    {
      case Key.Add: case Key.OemPlus: Resize(_scale * 1.25); break;
      case Key.Subtract: case Key.OemMinus: Resize(_scale / 1.25); break;
      case Key.D0: case Key.NumPad0: Resize(); break;
      case Key.D1: case Key.NumPad1: Resize(1); break;
      default: return false;
    }
    return true;
  }

  private void CanvasResized(object sender, SizeChangedEventArgs e) { if (_fit) Resize(); }
  private void ZoomIn(object sender, RoutedEventArgs e) => Resize(_scale * 1.25);
  private void ZoomOut(object sender, RoutedEventArgs e) => Resize(_scale / 1.25);
  private void Fit(object sender, RoutedEventArgs e) => Resize();
  private void ActualSize(object sender, RoutedEventArgs e) => Resize(1);

  private void ZoomWheel(object sender, MouseWheelEventArgs e)
  {
    if (Keyboard.Modifiers != ModifierKeys.Control) return;
    Resize(_scale * (e.Delta > 0 ? 1.2 : 1 / 1.2), e.GetPosition(Scroller));
    e.Handled = true;
  }

  private async void Save(object sender, RoutedEventArgs e)
  {
    if (_item?.Png is not { } png) return;
    var file = new SaveFileDialog
    {
      Title = "另存图片", AddExtension = true, DefaultExt = ".png", Filter = "PNG 图片|*.png",
      FileName = "贴友-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".png", OverwritePrompt = true
    };
    try
    {
      if (_parent.Dialog(() => file.ShowDialog(_parent)) != true) return;
      if (!file.FileName.EndsWith(".png", StringComparison.OrdinalIgnoreCase))
      { _parent.Notify("请选择 .png 文件名"); return; }
      await Task.Run(() => WriteImage(file.FileName, png));
      _parent.Notify("图片已保存");
    }
    catch (Exception ex) { _parent.Fail("picture.save", ex, "无法保存图片，请检查目录权限"); }
  }

  private static void WriteImage(string path, byte[] data)
  {
    byte[] png = ImageCodec.ForClipboard(data);
    string temporary = Path.Combine(Path.GetDirectoryName(path)!, ".tieu-" + Guid.NewGuid().ToString("N") + ".tmp");
    bool created = false;
    try
    {
      using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      {
        created = true;
        output.Write(png, 0, png.Length);
        output.Flush(true);
      }
      if (File.Exists(path)) File.Replace(temporary, path, null);
      else File.Move(temporary, path);
      created = false;
    }
    finally { if (created) File.Delete(temporary); }
  }
}
