using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using TieU.Capture;
using TieU.Storage;

namespace TieU.Desktop;

public partial class MainWindow
{
  private bool _exportCandidate;
  private bool _dragOnly;
  private bool _preparingDrag;
  private int _dragVersion;

  // Resolve the full record, never the visible snippet. Export only the actual
  // clipboard formats, with no history metadata, object serialization or files.
  internal static async Task<DataObject?> DragDataAsync(ClipItem clip)
  {
    var data = new DataObject();
    if (clip.Text is { } text)
      data.SetData(DataFormats.UnicodeText, text, false);
    else if (clip.Png is { } png)
    {
      var image = await Task.Run(() => ImageCodec.ForTransfer(png));
      data.SetData("PNG", new MemoryStream(image.png, false), false);
      data.SetData(DataFormats.Dib, new MemoryStream(image.dib, false), false);
    }
    else return null;
    return data;
  }

  private async Task ExportAsync()
  {
    long id = _selectedAtPress;
    CancelPress();
    if (id == 0 || _editing || _loading || IsSending || _chosen.Count > 0 || _session.Busy) return;
    int version = _dragVersion;
    bool Current() => _dragVersion == version && IsVisible && IsActive && !_session.Busy &&
      Selection?.Item?.Id == id && _chosen.Count == 0 && _menu?.IsOpen != true;
    void Guard(object sender, QueryContinueDragEventArgs e)
    {
      if (!Current() || e.EscapePressed)
      {
        e.Action = DragAction.Cancel;
        e.Handled = true;
      }
    }
    _editing = _preparingDrag = true;
    try
    {
      var clip = await _session.Data.Run(db => db.Get(id));
      if (clip == null || !Current() || Mouse.LeftButton != MouseButtonState.Pressed) return;
      var data = await DragDataAsync(clip);
      if (data == null || !Current() || Mouse.LeftButton != MouseButtonState.Pressed) return;
      _preparingDrag = false;
      PreviewQueryContinueDrag += Guard;
      // OLE owns the pointer from here until drop/cancel. Do not send a paste key.
      var effect = DragDrop.DoDragDrop(History, data, DragDropEffects.Copy);
      if (effect == DragDropEffects.Copy && !_fixed && IsVisible && version == _dragVersion) Conceal();
    }
    catch (Exception e) { if (Current()) Fail("record.drag", e, "无法拖出这条记录"); }
    finally
    {
      PreviewQueryContinueDrag -= Guard;
      _editing = _preparingDrag = false;
    }
  }
}
