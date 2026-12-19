using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Themes;
using TieU.Input;
using TieU.Storage;

namespace TieU.Desktop;

public partial class MainWindow
{
  private long _selectedAtPress;
  private Point _positionAtPress;
  private bool _chooseAtPress;
  private bool _editing;
  private ClipboardRequest? _submission;
  private bool _submissionCancelled;
  private bool _restoringFocus;

  internal void CancelSubmission()
  {
    if (_submission == null) return;
    // A cancelled continuation may not resume on the UI thread until after
    // the request deadline. The shared token alone cannot tell these apart.
    _submissionCancelled = true;
    _submission.Cancel();
  }

  private static bool ButtonAncestor(DependencyObject? child)
  {
    while (child != null)
    {
      if (child is ButtonBase or ScrollBar) return true;
      child = child is Visual or Visual3D ? VisualTreeHelper.GetParent(child) :
        child is FrameworkContentElement text ? text.Parent : null;
    }
    return false;
  }

  private void BeginClick(object sender, MouseButtonEventArgs e)
  {
    CancelPress();
    if (_loading || IsSending || _editing || ButtonAncestor(e.OriginalSource as DependencyObject) ||
        ((FrameworkElement)sender).DataContext is not ClipRow { Item: { } item } row) return;
    _interacted = true;
    _selectedAtPress = item.Id;
    _chooseAtPress = Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || _chosen.Count > 0;
    _dragOnly = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
    _pinCandidate = item.Pinned && !_chooseAtPress && !_dragOnly;
    _exportCandidate = !_chooseAtPress && !_pinCandidate;
    _positionAtPress = e.GetPosition(History);
    History.SelectedIndex = row.Index;
    e.Handled = true;
  }

  private void EndClick(object sender, MouseButtonEventArgs e)
  {
    _pinCandidate = false;
    _exportCandidate = false;
    long expected = _selectedAtPress;
    _selectedAtPress = 0;
    if (expected == 0 || IsSending || _loading || ButtonAncestor(e.OriginalSource as DependencyObject) ||
        ((FrameworkElement)sender).DataContext is not ClipRow { Item: { } item } row || item.Id != expected ||
        Moved(e.GetPosition(History))) return;
    e.Handled = true;
    if (_chooseAtPress || Keyboard.Modifiers.HasFlag(ModifierKeys.Control) || _chosen.Count > 0)
      Choose(row);
    else if (!_dragOnly) _ = CommitAsync(item.Id);
  }

  private void RowContext(object sender, MouseButtonEventArgs e)
  {
    if (_loading || IsSending || _editing || ((FrameworkElement)sender).DataContext is not ClipRow { Ready: true } row) return;
    e.Handled = true;
    ShowMenu((FrameworkElement)sender, row, true);
  }

  private void MoreClicked(object sender, RoutedEventArgs e)
  {
    if (!_loading && !IsSending && !_editing && ((FrameworkElement)sender).DataContext is ClipRow { Ready: true } row)
      ShowMenu((FrameworkElement)sender, row, false);
  }

  internal ContextMenu? CurrentMenu => _menu;

  internal ContextMenu CreateMenu(UIElement sender, bool mouse = false)
  {
    StopHover();
    if (_menu?.IsOpen == true) _menu.IsOpen = false;
    var menu = new ContextMenu
    {
      PlacementTarget = sender,
      Placement = mouse ? PlacementMode.MousePoint : PlacementMode.Bottom
    };
    menu.Closed += (_, _) =>
    {
      if (_menu == menu) _menu = null;
      _selectedAtPress = 0;
    };
    _menu = menu;
    return menu;
  }

  private void AddAction(ContextMenu menu, string label, string glyph, Func<Task> action, string shortcut = "", int rotation = 0)
  {
    var option = new MenuItem
    {
      Header = label,
      Icon = new Glyph { Kind = glyph, Width = 17, Height = 17,
        RenderTransform = rotation == 0 ? Transform.Identity : new RotateTransform(rotation),
        RenderTransformOrigin = new Point(.5, .5) },
      InputGestureText = shortcut
    };
    if (glyph == "Delete") option.SetResourceReference(ForegroundProperty, "Danger");
    option.Click += async (_, _) =>
    {
      try { await action(); }
      catch (Exception e) { Fail("menu", e); }
    };
    menu.Items.Add(option);
  }

  private void ShowMenu(FrameworkElement anchor, ClipRow row, bool mouse)
  {
    var item = row.Item;
    if (item == null) return;
    _interacted = true;
    History.SelectedIndex = row.Index;
    var menu = CreateMenu(anchor, mouse);
    menu.Resources["Glyph.Qr"] = Resources["Glyph.Qr"];
    if (CanSend(row.IsImage))
      AddAction(menu, _target?.WindowOnly == true ? "粘贴到原窗口" : "回贴到输入框",
        "ArrowReply", () => CommitAsync(item.Id), "Enter");
    AddAction(menu, "仅复制", "Copy", () => CommitAsync(item.Id, copyOnly: true), "Ctrl+C");
    if (item.Kind == ClipKind.Link)
      AddAction(menu, "打开链接", "Link", () => OpenLinkAsync(item.Id), "Ctrl+O");
    AddAction(menu, item.Kind == ClipKind.Image ? "预览图片" : "预览与编辑", "Eye", () => PreviewAsync(item.Id), "F2");
    if (row.IsImage)
      AddAction(menu, "贴到桌面", "Window", () => ShowVisualAsync(item.Id, true));
    else
      AddAction(menu, "生成二维码", "Qr", () => ShowVisualAsync(item.Id, false));
    if (item.Kind != ClipKind.Image)
      AddAction(menu, row.IsChosen ? "取消选择" : "选择并合并", "DocumentMultiple",
        () => { Choose(row); return Task.CompletedTask; }, "Ctrl+单击");
    menu.Items.Add(new Separator());
    AddAction(menu, row.HasNote ? "编辑备注" : "添加备注", "DocumentText",
      () => { EditNote(row); return Task.CompletedTask; }, "Ctrl+N");
    AddAction(menu, item.Pinned ? "取消置顶" : "置顶记录", item.Pinned ? "BookmarkFilled" : "Bookmark",
      () => PinAsync(item.Id), "Ctrl+P");
    if (item.Pinned && _chosen.Count == 0)
    {
      if (row.Index > 0)
        AddAction(menu, "上移置顶记录", "ArrowLeft", () => ShiftPinAsync(row, -1), "Ctrl+Shift+↑", 90);
      if (_rows != null && row.Index + 1 < _rows.Count && _rows[row.Index + 1].Item?.Pinned != false)
        AddAction(menu, "下移置顶记录", "ArrowLeft", () => ShiftPinAsync(row, 1), "Ctrl+Shift+↓", -90);
    }
    AddAction(menu, "删除记录", "Delete", () => DeleteAsync(item.Id), "Del");
    menu.IsOpen = true;
  }

  private void Choose(ClipRow row)
  {
    if (row.Item == null || _loading || IsSending) return;
    if (row.IsImage) { Notify("合并只支持文字和链接"); return; }
    if (!_chosen.Remove(row.Item.Id))
    {
      if (_chosen.Count >= 20) { Notify("一次最多合并 20 条文字"); return; }
      _chosen.Add(row.Item.Id);
    }
    _rows?.RefreshChoices();
    UpdateCommands();
    FocusSearch();
  }

  private void ClearSelection(object sender, RoutedEventArgs e) => CancelBatch();

  private void CancelBatch()
  {
    _chosen.Clear();
    _rows?.RefreshChoices();
    UpdateCommands();
    FocusSearch();
  }

  private async Task PinAsync(long id)
  {
    if (_editing || _loading || IsSending) return;
    int generation = _generation;
    _editing = true;
    try
    {
      bool pinned = await _session.Data.Run(db => db.TogglePin(id));
      if (_generation != generation) return;
      await ReloadAsync();
      Notify(pinned ? "已置顶，不会自动清理" : "已取消置顶");
      FocusSearch();
    }
    catch (Exception e) { Fail("history.pin", e); }
    finally { _editing = false; }
  }

  private async Task DeleteAsync(long id)
  {
    if (_editing || _loading || IsSending) return;
    int generation = _generation;
    int index = History.SelectedIndex;
    _editing = true;
    try
    {
      var removed = await _session.Data.Run(db => db.Delete(new[] { id }));
      if (_generation != generation) return;
      _chosen.Remove(id);
      _undoTimer.Stop();
      _deleted = null;
      await ReloadAsync(Math.Max(0, index));
      if (generation != _generation) return;
      if (removed.Count == 0) Notify("记录已不存在");
      else
      {
        _deleted = removed;
        _undoTimer.Interval = UndoWindow;
        _undoTimer.Start();
        Notify("已删除 1 条记录", true);
      }
      FocusSearch();
    }
    catch (Exception e) { Fail("history.delete", e, "删除失败，记录未更改"); }
    finally { _editing = false; }
  }

  private void Undo(object sender, RoutedEventArgs e) => _ = UndoAsync();

  private async Task UndoAsync()
  {
    if (_deleted == null || _editing || IsSending) return;
    var removed = _deleted;
    int generation = _generation;
    _editing = true;
    try
    {
      int added = await _session.Data.Run(db => db.RestoreDeleted(removed));
      if (generation != _generation) return;
      _deleted = null;
      _undoTimer.Stop();
      await ReloadAsync();
      Notify(added > 0 ? "已恢复记录" : "内容已在历史中");
      FocusSearch();
    }
    catch (Exception e) { Fail("history.undo", e); }
    finally { _editing = false; }
  }

  private void PreviewClicked(object sender, RoutedEventArgs e)
  {
    if (_loading || IsSending || _editing) return;
    var row = ((FrameworkElement)sender).DataContext as ClipRow ?? Selection;
    if (row?.Item != null)
    {
      History.SelectedIndex = row.Index;
      _ = PreviewAsync(row.Item.Id);
    }
  }

  private async Task PreviewAsync(long id)
  {
    _interacted = true;
    int generation = _generation;
    try
    {
      var clip = await _session.Data.Run(s => s.Get(id));
      if (generation != _generation || !InHistory || Selection?.Item?.Id != id) return;
      if (clip == null) { Notify("记录已不存在"); await ReloadAsync(); return; }
      SetPage(Preview, clip.Kind == ClipKind.Image ? "图片预览" : "文本预览");
      await Preview.OpenAsync(clip);
      UpdateTarget();
    }
    catch (Exception error)
    {
      if (_generation == generation && !InHistory) ReturnToList();
      Fail("preview", error, "无法预览这条记录");
    }
  }

  private void Merge(object sender, RoutedEventArgs e) => _ = MergeAsync();

  private async Task MergeAsync()
  {
    if (_chosen.Count == 0 || _loading || IsSending) return;
    int generation = _generation;
    long[] ids = _chosen.ToArray();
    try
    {
      string[]? parts = await _session.Data.Run(db =>
      {
        var values = new List<string>(ids.Length);
        int length = (ids.Length - 1) * Environment.NewLine.Length;
        foreach (long id in ids)
        {
          string? part = db.Get(id)?.Text;
          if (part == null) return null;
          length += part.Length;
          if (length > ClipboardMonitor.MaxTextLength) return Array.Empty<string>();
          values.Add(part);
        }
        return values.ToArray();
      });
      if (generation != _generation || !InHistory || !_chosen.SequenceEqual(ids)) return;
      if (parts == null) { CancelBatch(); Notify("部分记录已不存在，请重新选择"); return; }
      if (parts.Length == 0) { Notify("合并内容过长，请减少选择"); return; }
      SetPage(Preview, "合并预览");
      Preview.OpenMerged(parts);
      UpdateTarget();
    }
    catch (Exception error) { Fail("merge", error); }
  }

  private void CopyClicked(object sender, RoutedEventArgs e)
  {
    if (Selection?.Item is { } selected) _ = CommitAsync(selected.Id, copyOnly: true);
  }

  private void CommitClicked(object sender, RoutedEventArgs e)
  {
    if (Selection?.Item is { } selected) _ = CommitAsync(selected.Id);
  }

  internal async Task CommitAsync(long id, bool copyOnly = false, string? temporary = null)
  {
    if (_released || IsSending || _editing || _loading || !IsVisible || _session.Busy) return;
    using var request = new ClipboardRequest(1500);
    _submission = request;
    _submissionCancelled = false;
    int generation = _generation;
    bool sameWindow() => generation == _generation && IsVisible && !_released;
    bool current() => request.Active && sameWindow() && !_session.Busy;
    var target = copyOnly || !CanPaste ? null : _target;
    PasteOutcome? result = null;
    string? panelNotice = null;
    UpdateCommands();
    try
    {
      uint before = ClipboardWriter.CurrentSequence;
      ClipItem? clip = temporary == null ? await _session.Data.Run(db => db.Get(id), request.Token) : null;
      if (!current()) return;
      if (ClipboardWriter.CurrentSequence != before) { panelNotice = "剪贴板已有新内容，本次已取消"; return; }
      string? text = temporary ?? clip?.Text;
      uint sequence;
      if (text != null)
        sequence = await ClipboardWriter.WriteTextAsync(_hwnd, text, current, before, request);
      else if (clip?.Png != null)
        sequence = await ClipboardWriter.WriteImageAsync(_hwnd, clip.Png, current, before, request);
      else { panelNotice = "记录已不存在"; return; }
      if (!current()) return;
      if (sequence == 0) { panelNotice = "剪贴板有变化或响应太慢，已取消回贴"; return; }
      // WM_PASTE may return normally on a plain EDIT that cannot consume an image.
      bool textOnly = target?.TextOnly == true && text == null;
      if (target != null && !textOnly)
      {
        _restoringFocus = true;
        try { result = await _session.Focus.TryPasteAsync(target, sequence, current, image: text == null); }
        catch (Exception error)
        {
          // The clipboard was written, but an exception cannot tell us whether
          // the target received the paste. Never suggest an immediate retry.
          _session.Files.Log("clipboard.paste", error);
          result = PasteOutcome.Unconfirmed;
        }
        finally { _restoringFocus = false; }
      }
      if (!current()) return;
      if (result == PasteOutcome.Sent && !_fixed) { Conceal(); return; }
      if (Preview.IsVisible && !copyOnly && result == PasteOutcome.Sent)
      {
        CancelBatch();
        ReturnToList();
      }
      UpdateTarget();
      panelNotice = result switch
      {
        PasteOutcome.Sent => "已发送到 " + ClipRow.DisplayName(target!.ProcessName),
        null when textOnly => "原输入框只接受文字，图片已复制",
        null => "已复制到剪贴板",
        _ => null
      };
    }
    catch (OperationCanceledException) when (!request.Active) { }
    catch (Exception error)
    {
      if (current()) panelNotice = "无法写入剪贴板，请重试";
      _session.Files.Log(panelNotice == null ? "clipboard.cancelled" : "clipboard.commit", error);
    }
    finally
    {
      _submission = null;
      UpdateCommands();
      if (sameWindow()) FinishCommit(result, target?.WindowOnly == true, !request.Active, panelNotice);
    }
  }

  internal void FinishCommit(PasteOutcome? result, bool windowOnly, bool expired, string? panelNotice = null)
  {
    bool hide = !IsActive && !_fixed;
    if (panelNotice != null) Notify(panelNotice);
    else if (!_submissionCancelled && !_session.Busy)
    {
      // Route one final status after the focus handoff. Conceal clears in-panel
      // notices, and only fixed strings without app or record details may leave it.
      string? failure = result switch
      {
        PasteOutcome.Sent => null,
        PasteOutcome.ClipboardChanged => "剪贴板已有新内容，未发送",
        PasteOutcome.ClipboardBusy => "剪贴板仍被占用，未粘贴。请核对后按 Ctrl+V",
        PasteOutcome.Unconfirmed => "发送结果不确定，请检查原输入框",
        PasteOutcome.ModifiersHeld => "组合键尚未松开，已改为仅复制",
        PasteOutcome.TimedOut => "回贴超时，未粘贴。请检查剪贴板",
        _ when expired => "处理超时，已停止回贴，请检查剪贴板",
        null => null,
        _ when windowOnly => "未能确认原窗口的焦点，已改为仅复制",
        _ => "无法确认原输入框，已改为仅复制"
      };
      if (failure != null)
      {
        if (!hide || result == null) Notify(failure);
        else
        {
          try { _notifyTray?.Invoke(failure); }
          catch (Exception error) { _session.Files.Log("clipboard.notice", error); }
        }
      }
    }
    if (hide) Conceal();
  }
}
