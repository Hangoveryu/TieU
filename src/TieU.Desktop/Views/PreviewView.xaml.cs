using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Themes;
using TieU.Storage;

namespace TieU.Desktop.Views;

public partial class PreviewView : UserControl
{
  private MainWindow _parent = null!;
  private ClipItem? _item;
  private string _original = "";
  private string _verb = "复制";
  private string[]? _parts;
  private (string label, string value) _separator;
  private bool _reversed;
  private static readonly (string label, string value)[] Separators =
  {
    ("换行", Environment.NewLine), ("空格", " "), ("逗号", ","), ("顿号", "、"),
    ("制表符", "\t"), ("不分隔", "")
  };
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
    _verb = windowOnly ? "粘贴" : paste ? "回贴" : "复制";
    Copy.Visibility = paste ? Visibility.Visible : Visibility.Collapsed;
    RefreshSelection();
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

  internal void OpenMerged(string[] parts)
  {
    Clear();
    _parts = parts;
    _separator = Separators[0];
    _reversed = false;
    MergeOptions.Visibility = parts.Length > 1 ? Visibility.Visible : Visibility.Collapsed;
    Compose();
  }

  private void Compose()
  {
    if (_parts == null) return;
    Details.Text = $"{_parts.Length} 条 · {(_reversed ? "已反转" : "按选择顺序")}";
    SeparatorLabel.Text = _separator.label;
    AutomationProperties.SetName(SeparatorChoice, "分隔符，" + _separator.label);
    // 重新拼接原条目，不按换行拆分用户复制的多行文本。
    var ordered = _reversed ? _parts.AsEnumerable().Reverse() : _parts.AsEnumerable();
    SetText(string.Join(_separator.value, ordered), "DocumentMultiple");
  }

  private void ReverseOrder(object sender, RoutedEventArgs e)
  {
    if (!MergeOptions.IsEnabled || _parts == null) return;
    _reversed = !_reversed;
    Compose();
  }

  private void ChooseSeparator(object sender, RoutedEventArgs e)
  {
    var menu = _parent.CreateMenu(SeparatorChoice);
    foreach (var option in Separators)
    {
      var item = new MenuItem { Header = option.label };
      if (option == _separator)
        item.Icon = new Glyph { Kind = "Checkmark", Width = 16, Height = 16 };
      item.Click += (_, _) =>
      {
        if (!MergeOptions.IsEnabled || _parts == null) return;
        _separator = option;
        Compose();
      };
      menu.Items.Add(item);
    }
    menu.IsOpen = true;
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
    // 先还原再重组，避免分隔符或顺序变化覆盖临时编辑。
    MergeOptions.IsEnabled = !Revert.IsEnabled;
    Default.IsEnabled = Copy.IsEnabled = FormatButton.IsEnabled = Editor.Text.Length > 0;
    RefreshSelection();
  }

  private void RefreshSelection()
  {
    int length = _isImage ? 0 : Editor.SelectionLength;
    Default.Content = length > 0 ? _verb + "选区" : _verb;
    Copy.Content = length > 0 ? "复制选区" : "仅复制";
    FormatLabel.Text = length > 0 ? "处理选区" : "处理文本";
    AutomationProperties.SetName(FormatButton, FormatLabel.Text);
    Stats.Text = MergeOptions.Visibility == Visibility.Visible && !MergeOptions.IsEnabled
      ? "还原后可调整合并方式"
      : length > 0 ? $"已选 {length:N0} / {Editor.Text.Length:N0} 字符"
                   : $"{Editor.Text.Length:N0} 字符 · 修改不影响原记录";
  }

  private void SelectionChanged(object sender, RoutedEventArgs e)
  {
    _parent?.CancelSubmission();
    if (Stats != null) RefreshSelection();
  }

  private void EditorCommand(object sender, ExecutedRoutedEventArgs e)
  {
    if (e.Command != ApplicationCommands.Copy || Editor.SelectionLength == 0) return;
    e.Handled = true;
    Submit(true);
  }

  private void ChooseFormat(object sender, RoutedEventArgs e)
  {
    var menu = _parent.CreateMenu(FormatButton);
    int version = _version;
    void Add(string label, Func<string, string> process)
    {
      var item = new MenuItem { Header = label };
      item.Click += (_, _) =>
      {
        if (version != _version || !IsVisible) return;
        bool selected = Editor.SelectionLength > 0;
        string text = selected ? Editor.SelectedText : Editor.Text;
        string result = process(text);
        if (result.Length == 0) { _parent.Notify("处理后没有文字，已保留原内容"); return; }
        if (result != text)
        {
          int start = selected ? Editor.SelectionStart : 0;
          if (!selected) Editor.SelectAll();
          Editor.SelectedText = result;
          Editor.Select(start, selected ? result.Length : 0);
        }
        Editor.Focus();
      };
      menu.Items.Add(item);
    }
    Add("去除首尾空白", text => text.Trim());
    Add("移除空行", PreviewText.RemoveBlankLines);
    Add("合为一行", PreviewText.JoinLines);
    Add("按行去重", PreviewText.DistinctLines);
    menu.IsOpen = true;
  }

  internal void Clear()
  {
    _version++;
    _isImage = false;
    _item = null;
    _parts = null;
    MergeOptions.Visibility = Visibility.Collapsed;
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
    string? text = _isImage ? null : Editor.SelectionLength > 0 ? Editor.SelectedText : Editor.Text;
    _ = _parent.CommitAsync(_item?.Id ?? 0, copyOnly, text);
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
