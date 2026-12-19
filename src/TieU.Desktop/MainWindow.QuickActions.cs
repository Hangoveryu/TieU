using System;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using TieU.Desktop.History;
using TieU.Storage;

namespace TieU.Desktop;

public partial class MainWindow
{
  private readonly Action<Uri> _openWeb;
  private long _middleId;
  private bool _pinCandidate;
  private bool _draggingPin;

  internal static Uri? WebAddress(string? value)
  {
    if (value == null) return null;
    string address = value.Trim(' ');
    if (address.Length is 0 or > 65519 ||
        (!address.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
         !address.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) ||
        address.Any(c => char.IsControl(c) || char.IsWhiteSpace(c) || c is '\\' or '"' or '<' or '>' ||
          char.GetUnicodeCategory(c) == UnicodeCategory.Format) ||
        !Uri.TryCreate(address, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
        uri.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
        uri.UserInfo.Length != 0 || uri.IsFile || uri.IsUnc) return null;
    // Also reject an empty user-info prefix: different URL handlers display it differently.
    int start = address.IndexOf("://", StringComparison.Ordinal) + 3;
    int end = address.IndexOfAny(new[] { '/', '?', '#' }, start);
    return address.IndexOf('@', start, (end < 0 ? address.Length : end) - start) < 0 ? uri : null;
  }

  private static void OpenDefaultBrowser(Uri uri)
  {
    using var process = Process.Start(new ProcessStartInfo(uri.AbsoluteUri)
    {
      UseShellExecute = true, Verb = "open", ErrorDialog = false
    });
  }

  private async Task OpenLinkAsync(long id)
  {
    if (_editing || _loading || IsSending || _session.Busy || !InHistory) return;
    var snapshot = _rows;
    _editing = true;
    try
    {
      // Search returns a snippet. Resolve the whole URL by stable ID only on explicit request.
      var item = await _session.Data.Run(db => db.Get(id));
      if (_rows != snapshot || Selection?.Item?.Id != id || !IsVisible || _session.Busy) return;
      if (item?.Kind != ClipKind.Link || WebAddress(item.Text) is not { } address)
      {
        Notify("无法打开此链接，请先核对完整地址");
        return;
      }
      _openWeb(address);
    }
    catch (Exception error) { Fail("link.open", error, "打开失败，请检查默认浏览器"); }
    finally { _editing = false; }
  }

  private void BeginMiddle(object sender, MouseButtonEventArgs e)
  {
    if (e.ChangedButton != MouseButton.Middle) return;
    CancelPress();
    if (_editing || _loading || IsSending || _chosen.Count > 0 || e.ClickCount > 1 ||
        ButtonAncestor(e.OriginalSource as DependencyObject) ||
        sender is not FrameworkElement { DataContext: ClipRow { Item: { } item } row }) return;
    e.Handled = true;
    _interacted = true;
    _middleId = item.Id;
    _positionAtPress = e.GetPosition(History);
    History.SelectedIndex = row.Index;
  }

  private void EndMiddle(object sender, MouseButtonEventArgs e)
  {
    if (e.ChangedButton != MouseButton.Middle || _middleId == 0) return;
    long id = _middleId;
    _middleId = 0;
    e.Handled = true;
    if (Moved(e.GetPosition(History)) || ButtonAncestor(e.OriginalSource as DependencyObject) ||
        sender is not FrameworkElement { DataContext: ClipRow { Item: { } item } } || item.Id != id) return;
    _ = DeleteAsync(id);
  }

  private bool Moved(Point point) =>
    Math.Abs(point.X - _positionAtPress.X) > SystemParameters.MinimumHorizontalDragDistance ||
    Math.Abs(point.Y - _positionAtPress.Y) > SystemParameters.MinimumVerticalDragDistance;

  private Task ShiftPinAsync(ClipRow from, int delta)
  {
    int index = from.Index + delta;
    if (_rows == null || _rows.IndexOf(from) < 0 || index < 0 || index >= _rows.Count ||
        from.Item is not { Pinned: true } item || _rows[index].Item?.Pinned == false)
      return Task.CompletedTask;
    return MovePinAsync(item.Id, _rows.IdAt(index), delta > 0, index);
  }

  private async Task MovePinAsync(long id, long target, bool after, int selection)
  {
    if (_editing || _loading || IsSending || _chosen.Count > 0 || !InHistory || _session.Busy) return;
    int generation = _generation;
    var snapshot = _rows;
    _editing = true;
    try
    {
      bool moved = await _session.Data.Run(db => db.MovePinned(id, target, after));
      if (generation != _generation || !InHistory || snapshot != _rows || _loading) return;
      if (moved) await ReloadAsync(selection);
      if (generation == _generation) FocusSearch();
    }
    catch (Exception e) { Fail("pin.order", e, "无法调整置顶顺序，请刷新后重试"); }
    finally { _editing = false; }
  }

  private void CancelPress()
  {
    _exportCandidate = false;
    ++_dragVersion;
    _selectedAtPress = _middleId = 0;
    _pinCandidate = false;
    if (!_draggingPin) return;
    _draggingPin = false;
    DropLine.Visibility = Visibility.Collapsed;
    History.ClearValue(CursorProperty);
    if (History.IsMouseCaptured) History.ReleaseMouseCapture();
  }

  private void CaptureEnded(object sender, MouseEventArgs e)
  {
    if (_draggingPin && !History.IsMouseCaptured) CancelPress();
  }

  private void DragRecord(object sender, MouseEventArgs e)
  {
    if (!_pinCandidate && !_exportCandidate) return;
    if (e.LeftButton != MouseButtonState.Pressed) { CancelPress(); return; }
    Point position = e.GetPosition(History);
    if (!_draggingPin && !Moved(position)) return;
    e.Handled = true;
    if (_exportCandidate) { _ = ExportAsync(); return; }
    if (!_draggingPin && !History.CaptureMouse()) { CancelPress(); return; }
    TrackPin(position);
  }

  internal void TrackPin(Point position)
  {
    if (!_pinCandidate) return;
    if (!_draggingPin)
    {
      _draggingPin = true;
      if (_selectedAtPress == 0 || _loading || _editing || IsSending ||
          Selection?.Item?.Id != _selectedAtPress)
      {
        CancelPress();
        return;
      }
      History.Cursor = Cursors.SizeNS;
    }
    ShowDropTarget(position);
  }

  // Hit-test only our own virtualized rows. No OLE drag payload or clipboard write.
  private (ClipRow row, bool after, double y)? PinTarget(Point point)
  {
    if (point.X < 0 || point.X >= History.ActualWidth || point.Y < 0 || point.Y >= History.ActualHeight)
      return null;
    // The five-DIP gutter is a natural place to release. Accept either adjacent
    // pinned edge there without treating headings or blank list space as rows.
    var box = HitPin(point);
    if (box == null)
      box = HitPin(new Point(point.X, point.Y - 3)) ?? HitPin(new Point(point.X, point.Y + 3));
    if (box?.DataContext is not ClipRow row || row.Item!.Id == _selectedAtPress) return null;
    double top = box.TranslatePoint(new Point(), History).Y;
    bool after = point.Y >= top + box.ActualHeight / 2;
    return (row, after, top + (after ? box.ActualHeight + 1 : -3));
  }

  private Border? HitPin(Point point)
  {
    var visual = History.InputHitTest(point) as DependencyObject;
    while (visual != null && visual != History)
    {
      if (visual is Border { Name: "Row", DataContext: ClipRow { Pinned: true } } box) return box;
      visual = visual is Visual ? VisualTreeHelper.GetParent(visual) : (visual as FrameworkContentElement)?.Parent;
    }
    return null;
  }

  private void ShowDropTarget(Point point)
  {
    if (PinTarget(point) is not { } target || DestinationIndex(target.row, target.after) == History.SelectedIndex)
    {
      DropLine.Visibility = Visibility.Collapsed;
      return;
    }
    DropLine.Margin = new Thickness(12, Math.Max(0, Math.Min(History.ActualHeight - 2, target.y)), 16, 0);
    DropLine.Visibility = Visibility.Visible;
  }

  private int DestinationIndex(ClipRow row, bool after) =>
    row.Index + (after ? 1 : 0) - (History.SelectedIndex < row.Index ? 1 : 0);

  private void DropPinned(object sender, MouseButtonEventArgs e)
  {
    if (!_draggingPin) return;
    e.Handled = true;
    FinishPin(e.GetPosition(History));
  }

  internal void FinishPin(Point point)
  {
    if (!_draggingPin) return;
    long id = _selectedAtPress;
    var destination = PinTarget(point);
    CancelPress();
    if (destination is not { } target || Selection?.Item?.Id != id) return;
    int slot = DestinationIndex(target.row, target.after);
    if (slot != History.SelectedIndex)
      _ = MovePinAsync(id, target.row.Item!.Id, target.after, slot);
  }
}
