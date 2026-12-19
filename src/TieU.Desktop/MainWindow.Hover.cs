using System;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.History;

namespace TieU.Desktop;

public partial class MainWindow
{
  private readonly DispatcherTimer _hoverDelay = new(DispatcherPriority.Background)
    { Interval = TimeSpan.FromMilliseconds(480) };
  private FrameworkElement? _hoverAnchor;
  private int _hoverVersion;
  private bool _readingPeek;

  // Wait for deliberate pointer motion. Merely opening the panel beside the
  // pointer should never expand a private message on a neighbouring screen.
  private void HoverMove(object sender, MouseEventArgs e)
  {
    if (e.LeftButton != MouseButtonState.Released || e.RightButton != MouseButtonState.Released ||
        ButtonAncestor(e.OriginalSource as DependencyObject))
    {
      StopHover();
      return;
    }
    QueueHover((FrameworkElement)sender);
  }

  private void HoverLeft(object sender, MouseEventArgs e) => StopHover();

  private bool CanPeek => Prefs.HoverPreview && InHistory && IsVisible && !IsSending && !_loading &&
    !_editing && !_session.Busy && _menu?.IsOpen != true && _selectedAtPress == 0 && _chosen.Count == 0;

  internal void QueueHover(FrameworkElement anchor)
  {
    if (anchor == _hoverAnchor) return;
    StopHover();
    if (!CanPeek || anchor.DataContext is not ClipRow { Item: { } item } row) return;
    if (!row.IsImage && !row.HasNote && item.Text is { Length: < 32 } text &&
        text.IndexOf('\r') < 0 && text.IndexOf('\n') < 0) return;
    _hoverAnchor = anchor;
    anchor.DataContextChanged += HoverRecycled;
    _hoverDelay.Start();
  }

  private void HoverRecycled(object sender, DependencyPropertyChangedEventArgs e) => StopHover();

  internal void StopHover()
  {
    if (_hoverAnchor == null) return;
    ++_hoverVersion;
    _hoverDelay.Stop();
    _hoverAnchor.DataContextChanged -= HoverRecycled;
    _hoverAnchor = null;
    Peek.IsOpen = false;
    Peek.PlacementTarget = null;
    PeekImage.Source = null;
    PeekText.Text = PeekHint.Text = "";
  }

  private static string Excerpt(string value)
  {
    var result = new StringBuilder(Math.Min(1024, value.Length));
    foreach (char c in value.Take(1024))
      if (c is '\n' or '\r' or '\t' || !char.IsControl(c) && c is not
        (>= '\u202a' and <= '\u202e') and not (>= '\u2066' and <= '\u2069'))
        result.Append(c);
    if (result.Length > 0 && char.IsHighSurrogate(result[result.Length - 1])) result.Length--;
    if (value.Length > 1024) result.Append('…');
    return result.ToString();
  }

  private async void HoverElapsed(object? sender, EventArgs e)
  {
    if (_readingPeek) return;
    _hoverDelay.Stop();
    if (!CanPeek || _hoverAnchor is not { IsVisible: true, DataContext: ClipRow { Item: { } item } } anchor)
    { StopHover(); return; }
    int version = _hoverVersion;
    bool Current() => version == _hoverVersion && CanPeek && anchor.IsVisible;
    _readingPeek = true;
    try
    {
      // Avoid decoding a full multi-monitor screenshot simply because the pointer paused.
      bool picture = item.Kind == Storage.ClipKind.Image;
      if (picture)
      {
        bool large = (long)item.Width * item.Height > 4 * 1024 * 1024 || item.ByteCount > 8 * 1024 * 1024;
        var png = await _session.Data.Run(db => large ? db.GetThumbnail(item.Id) : db.Get(item.Id)?.Png);
        if (png == null || !Current()) return;
        var preview = await Task.Run(() => Views.FloatingImageWindow.Prepare(ImageCodec.Decode(png), 640));
        if (!Current()) return;
        PeekImage.Source = preview;
        PeekHint.Text = $"{item.Width} × {item.Height}　·　F2 查看原图";
      }
      else
      {
        var text = await _session.Data.Run(db => db.Get(item.Id)?.Text);
        if (text == null || !Current()) return;
        PeekText.Text = Excerpt(text);
        PeekHint.Text = "F2 查看全文与编辑";
      }
      PeekImage.Visibility = picture ? Visibility.Visible : Visibility.Collapsed;
      PeekText.Visibility = picture ? Visibility.Collapsed : Visibility.Visible;
      Peek.PlacementTarget = anchor;
      Peek.IsOpen = true;
    }
    catch (Exception error)
    {
      if (Current()) _session.Files.Log("record.peek", error);
    }
    finally { _readingPeek = false; }
  }
}
