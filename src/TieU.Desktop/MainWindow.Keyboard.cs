using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace TieU.Desktop;

public partial class MainWindow
{
  private long _quickId;
  private TextComposition? _composition;

  private void WatchComposition()
  {
    // Some IMEs deliver ordinary navigation / confirmation keys between these events.
    // The focused editor owns those keys until the composition ends or it loses focus.
    AddHandler(TextCompositionManager.PreviewTextInputStartEvent, new TextCompositionEventHandler((_, e) =>
    {
      if (Keyboard.FocusedElement is not TextBox) return;
      _composition = e.TextComposition;
      _quickId = 0;
      AltHints = false;
    }), true);
    AddHandler(TextCompositionManager.PreviewTextInputEvent, new TextCompositionEventHandler((_, e) =>
    {
      if (_composition == e.TextComposition) _composition = null;
    }), true);
    AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler((_, _) => _composition = null), true);
  }

  private void KeyPressed(object sender, KeyEventArgs e)
  {
    StopHover();
    if (_preparingDrag && e.Key == Key.Escape)
    {
      CancelPress();
      e.Handled = true;
      return;
    }
    // A new key supersedes the old number, even when the new choice is invalid.
    if (!e.IsRepeat) _quickId = 0;
    if (_composition != null || e.Handled || e.Key is Key.ImeProcessed or Key.DeadCharProcessed ||
        _modal || _menu?.IsOpen == true) return;
    Key key = e.Key == Key.System ? e.SystemKey : e.Key;
    var modifiers = Keyboard.Modifiers;
    bool ctrl = modifiers == ModifierKeys.Control;
    bool plain = modifiers == ModifierKeys.None;

    if (_draggingPin)
    {
      if (key == Key.Escape) CancelPress();
      e.Handled = true;
      return;
    }

    if (Options.IsVisible && Options.HandleKey(key, modifiers))
    {
      e.Handled = true;
      return;
    }
    if (key == Key.Escape && plain)
    {
      e.Handled = true;
      CancelSubmission();
      if (!InHistory) ReturnToList();
      else if (_chosen.Count > 0) CancelBatch();
      else if (Filtered) ResetConditions();
      else if (!_fixed) Conceal();
      else FocusSearch();
      return;
    }
    if (!InHistory)
    {
      if (NoteEditor.IsKeyboardFocused && plain && key == Key.Enter)
      {
        e.Handled = true;
        if (!e.IsRepeat) SaveNote(NoteSave, e);
      }
      else if (Preview.IsVisible && ctrl && key == Key.Enter) { e.Handled = true; Preview.Submit(false); }
      else if (Preview.IsVisible && (ctrl || (key == Key.OemPlus &&
        modifiers == (ModifierKeys.Control | ModifierKeys.Shift)))) e.Handled = Preview.HandleZoom(key);
      return;
    }
    if (key is Key.LeftAlt or Key.RightAlt)
    {
      if (modifiers.HasFlag(ModifierKeys.Control) || modifiers.HasFlag(ModifierKeys.Shift)) return;
      AltHints = true;
      e.Handled = true;
      return;
    }
    if (modifiers == ModifierKeys.Alt && key >= Key.D1 && key <= Key.D9)
    {
      e.Handled = true;
      int index = key - Key.D1;
      if (AltHints && !e.IsRepeat && !_loading && !_editing && !IsSending && _chosen.Count == 0 &&
          _rows != null && index < _rows.Count)
      {
        MoveTo(index);
        _quickId = Selection?.Item?.Id ?? 0;
      }
      return;
    }
    if (ctrl && key == Key.F)
    {
      e.Handled = true;
      FocusSearch();
      Search.SelectAll();
      return;
    }
    if (ctrl && key == Key.OemComma) { e.Handled = true; ShowOptions(); return; }
    if (ctrl && key == Key.Z && _deleted != null) { e.Handled = true; _ = UndoAsync(); return; }
    if (Keyboard.FocusedElement is ButtonBase && key is Key.Space or Key.Enter) return;
    if (plain && key is Key.Up or Key.Down or Key.PageUp or Key.PageDown)
    {
      e.Handled = true;
      int step = key is Key.PageDown or Key.PageUp ? Math.Max(1, (int)(History.ActualHeight / 62)) : 1;
      MoveTo(History.SelectedIndex + (key is Key.Up or Key.PageUp ? -step : step));
      FocusSearch();
      return;
    }
    if (ctrl && key is Key.Home or Key.End && Search.Text.Length == 0 && _rows != null)
    {
      e.Handled = true;
      MoveTo(key == Key.Home ? 0 : _rows.Count - 1);
      FocusSearch();
      return;
    }
    if (key == Key.F5 && plain) { e.Handled = true; _ = ReloadAsync(); return; }
    if (key == Key.Enter && plain && _chosen.Count != 0)
    {
      e.Handled = true;
      if (!e.IsRepeat) _ = MergeAsync();
      return;
    }
    if (Selection?.Item is not { } item || IsSending || _editing) return;
    if (ctrl && key == Key.N)
    {
      e.Handled = true;
      if (!e.IsRepeat) EditNote(Selection);
    }
    else if (ctrl && key == Key.O && Selection.IsLink)
    {
      e.Handled = true;
      if (!e.IsRepeat) _ = OpenLinkAsync(item.Id);
    }
    else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && key is Key.Up or Key.Down &&
             item.Pinned && _chosen.Count == 0)
    {
      e.Handled = true;
      if (!e.IsRepeat) _ = ShiftPinAsync(Selection, key == Key.Up ? -1 : 1);
    }
    else if (plain && key == Key.Enter)
    {
      e.Handled = true;
      if (!e.IsRepeat) _ = CommitAsync(item.Id);
    }
    else if (ctrl && key == Key.C && (!Search.IsKeyboardFocused || Search.SelectionLength == 0))
    {
      e.Handled = true;
      if (!e.IsRepeat) _ = CommitAsync(item.Id, copyOnly: true);
    }
    else if (ctrl && key == Key.P)
    {
      e.Handled = true;
      if (!e.IsRepeat) _ = PinAsync(item.Id);
    }
    else if (key == Key.Delete && plain && Search.Text.Length == 0)
    {
      e.Handled = true;
      if (!e.IsRepeat) _ = DeleteAsync(item.Id);
    }
    else if (key == Key.F2 && plain)
    {
      e.Handled = true;
      if (!e.IsRepeat) _ = PreviewAsync(item.Id);
    }
    else if (ctrl && key == Key.M)
    {
      e.Handled = true;
      if (!e.IsRepeat) Choose(Selection);
    }
    else if (key == Key.Apps || (key == Key.F10 && modifiers == ModifierKeys.Shift))
    {
      e.Handled = true;
      if (History.ItemContainerGenerator.ContainerFromIndex(History.SelectedIndex) is FrameworkElement anchor)
        ShowMenu(anchor, Selection, false);
    }
  }

  private void KeyReleased(object sender, KeyEventArgs e)
  {
    var key = e.Key == Key.System ? e.SystemKey : e.Key;
    if (key is not (Key.LeftAlt or Key.RightAlt) || !AltHints) return;
    AltHints = false;
    e.Handled = true;
    long id = _quickId;
    _quickId = 0;
    if (id > 0 && Selection?.Item?.Id == id && Keyboard.Modifiers == ModifierKeys.None && IsActive)
      _ = CommitAsync(id);
  }
}
