using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Services;
using TieU.Desktop.Views;

namespace TieU.Desktop;

public partial class MainWindow
{
  private long _noteId;

  private void CodeSizeChanged(object sender, SizeChangedEventArgs args) => FitCode();

  private void FitCode()
  {
    if (CodePicture.Source is not BitmapSource code) return;
    double space = Math.Min(324, Math.Min(CodeArea.ActualWidth, CodeArea.ActualHeight));
    if (space > 0)
      CodePicture.Width = CodePicture.Height = OfflineQr.DisplaySize(code, space, VisualTreeHelper.GetDpi(this).DpiScaleX);
  }

  private void ShowFoldedPins(int count)
  {
    ExpandPins.Visibility = count > 0 ? Visibility.Visible : Visibility.Collapsed;
    FoldedCount.Text = count > 0 ? count.ToString("N0") : "";
  }

  private async void ToggleFold(object sender, RoutedEventArgs args)
  {
    if (Filtered || !InHistory || _editing || _loading || IsSending || _session.Busy) return;
    bool collapse = sender != ExpandPins;
    int generation = _generation;
    _editing = true;
    try
    {
      await _session.Data.Execute(db => db.SetSetting("pins_collapsed", collapse ? "1" : "0"));
      Prefs.PinsCollapsed = collapse;
      if (generation != _generation || !InHistory || Filtered) return;
      await ReloadAsync();
      FocusSearch();
    }
    catch (Exception e) { Fail("pins.fold", e, "无法保存置顶显示方式"); }
    finally { _editing = false; }
  }

  private void SetToolPage(FrameworkElement page)
  {
    NotePage.Visibility = page == NotePage ? Visibility.Visible : Visibility.Collapsed;
    CodePage.Visibility = page == CodePage ? Visibility.Visible : Visibility.Collapsed;
    if (page != NotePage)
    {
      _noteId = 0;
      NoteImage.DataContext = null;
      NoteEditor.Clear();
      NoteOriginal.Text = "";
    }
    if (page != CodePage)
    {
      CodePicture.Source = null;
      CodeCaption.Text = "";
    }
  }

  private void EditNote(ClipRow row)
  {
    if (row.Item == null || _editing || IsSending || !InHistory || !IsVisible ||
        Selection != row || _session.Busy) return;
    _interacted = true;
    _noteId = row.Item.Id;
    SetPage(NotePage, row.HasNote ? "编辑备注" : "添加备注");
    NoteImage.DataContext = row;
    NoteOriginal.Text = row.Title;
    NoteEditor.Text = row.Note;
    NoteEditor.SelectAll();
    Keyboard.Focus(NoteEditor);
  }

  private async void SaveNote(object sender, RoutedEventArgs args)
  {
    if (!NotePage.IsVisible || _noteId == 0 || _editing || _session.Busy) return;
    int index = History.SelectedIndex, generation = _generation;
    long id = _noteId;
    string note = NoteEditor.Text.Trim();
    _editing = true;
    NoteEditor.IsReadOnly = true;
    NoteSave.IsEnabled = false;
    try
    {
      bool found = await _session.Data.Run(db => db.SetNote(id, note));
      if (generation != _generation) return;
      if (id == _noteId) ReturnToList();
      if (!InHistory) return;
      await ReloadAsync(Math.Max(0, index));
      if (generation == _generation && InHistory)
        Notify(!found ? "记录已不存在" : note.Length == 0 ? "已移除备注" : "已保存备注");
    }
    catch (ArgumentException) { Notify("请使用单行文字，最多 80 个字符"); }
    catch (Exception e) { Fail("note.save", e, "未能保存备注"); }
    finally
    {
      NoteEditor.IsReadOnly = false;
      NoteSave.IsEnabled = true;
      _editing = false;
    }
  }

  private async Task ShowVisualAsync(long id, bool floating)
  {
    if (_editing || IsSending || !InHistory || !IsVisible || _session.Busy || Selection?.Item?.Id != id) return;
    int generation = _generation;
    var list = _rows;
    bool Current() => generation == _generation && list == _rows && IsVisible && InHistory &&
      !_session.Busy && Selection?.Item?.Id == id;
    _editing = true;
    try
    {
      var clip = await _session.Data.Run(db => db.Get(id));
      if (!Current()) return;
      if (clip == null) { Notify("记录已不存在"); return; }
      if (floating && clip.Png is { } png)
      {
        var image = await Task.Run(() => FloatingImageWindow.Prepare(ImageCodec.Decode(png)));
        if (!Current()) return;
        if (!FloatingImageWindow.ShowImage(image, this)) Notify("贴图已达上限，请先关闭一张");
        else if (!_fixed) Conceal();
      }
      else if (!floating && clip.Text is { } text)
      {
        var code = await Task.Run(() => OfflineQr.Create(text));
        if (!Current()) return;
        if (code == null)
        {
          Notify($"无法生成二维码，请使用不超过 {OfflineQr.MaxBytes} 字节的短文本");
          return;
        }
        SetPage(CodePage, "离线二维码");
        CodePicture.Source = code;
        FitCode();
        CodeCaption.Text = ClipRow.DisplayValue(text, "");
        Keyboard.Focus(Back);
      }
    }
    catch (Exception error)
    {
      if (Current()) Fail("record.visual", error, floating ? "无法打开图片" : "无法生成二维码");
    }
    finally { _editing = false; }
  }
}
