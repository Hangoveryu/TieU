using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.History;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  [DllImport("user32.dll")] private static extern bool GetKeyboardState([Out] byte[] keys);
  [DllImport("user32.dll")] private static extern bool SetKeyboardState(byte[] keys);

  // Only called on the private station checked in Main. Change the calling thread's
  // queue synchronously while raising a routed event, never the physical keyboard.
  private static bool WithModifiers(ModifierKeys modifiers, RoutedEventArgs args, UIElement target)
  {
    var saved = new byte[256];
    Check(GetKeyboardState(saved), "read private queue state");
    var keys = new byte[256];
    if (modifiers.HasFlag(ModifierKeys.Control)) keys[0x11] = keys[0xa2] = 0x80;
    if (modifiers.HasFlag(ModifierKeys.Alt)) keys[0x12] = keys[0xa4] = 0x80;
    if (modifiers.HasFlag(ModifierKeys.Shift)) keys[0x10] = keys[0xa0] = 0x80;
    try
    {
      Check(SetKeyboardState(keys) && Keyboard.Modifiers == modifiers, "private modifiers " + modifiers);
      target.RaiseEvent(args);
      return args.Handled;
    }
    finally { Check(SetKeyboardState(saved), "restore private queue state"); }
  }

  private static Border VisibleRow(DependencyObject parent)
  {
    Border? Find(DependencyObject visual)
    {
      if (visual is Border { Name: "Row" } row) return row;
      for (int i = 0; i < VisualTreeHelper.GetChildrenCount(visual); i++)
        if (Find(VisualTreeHelper.GetChild(visual, i)) is { } found) return found;
      return null;
    }
    return Find(parent) ?? throw new InvalidOperationException("row missing");
  }

  private static string AccessibleName(UIElement element) =>
    UIElementAutomationPeer.CreatePeerForElement(element)?.GetName() ?? "";

  private static async Task Interactions(MainWindow panel)
  {
    bool KeyInput(Key key, ModifierKeys modifiers = ModifierKeys.None, bool up = false) =>
      WithModifiers(modifiers, new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel),
        Environment.TickCount, key)
        { RoutedEvent = up ? Keyboard.PreviewKeyUpEvent : Keyboard.PreviewKeyDownEvent },
        Keyboard.FocusedElement as UIElement ?? panel);

    void MouseInput(int index, bool down, ModifierKeys modifiers = ModifierKeys.None) =>
      WithModifiers(modifiers, new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        { RoutedEvent = down ? UIElement.PreviewMouseLeftButtonDownEvent : UIElement.PreviewMouseLeftButtonUpEvent },
        VisibleRow(panel.History.ItemContainerGenerator.ContainerFromIndex(index)));

    var items = panel.History.Items.Cast<ClipRow>().ToArray();
    const ModifierKeys ctrl = ModifierKeys.Control, alt = ModifierKeys.Alt;
    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    Check(items.Length == 7 && panel.Commit.IsEnabled && panel.Search.Focus(), "interaction fixture");
    uint before = ClipboardWriter.CurrentSequence;
    MouseInput(1, true, ctrl);
    MouseInput(1, false);
    Check(items[1].IsChosen && panel.BatchBar.IsVisible, "Ctrl released before mouse up must still select");
    Check(items[1].AccessibleText.Contains("合并第 1 条"), "accessible selection order");
    MouseInput(0, true);
    MouseInput(0, false);
    Check(items[0].Order == "2" && KeyInput(Key.Enter), "second choice and merge");
    await Until(() => panel.Preview.IsVisible && panel.Preview.Editor.Text.Length > 0, "merge preview");
    Check(panel.Preview.Editor.Text == items[1].Item!.Text + Environment.NewLine + items[0].Item!.Text,
      "merge order follows clicks");
    await Snap(panel, "merge");
    await CheckPreviewActions(panel);
    KeyPress(panel, Key.Escape);
    KeyPress(panel, Key.Escape);
    Check(panel.DefaultBar.IsVisible && !items[1].IsChosen, "exit merge");
    MouseInput(1, true);
    MouseInput(0, false);
    Check(panel.Commit.IsEnabled && !items[0].IsChosen, "no click through on drift");
    panel.History.SelectedIndex = items.First(x => x.IsImage).Index;
    Check(KeyInput(Key.M, ctrl) && !panel.BatchBar.IsVisible, "image excluded from merge");
    panel.History.SelectedIndex = 1;
    Check(KeyInput(Key.M, ctrl) && items[1].Order == "1", "keyboard selection");
    KeyPress(panel, Key.Escape);
    Check(KeyInput(Key.LeftAlt, alt) && KeyInput(Key.D2, alt) && KeyInput(Key.D9, alt), "change quick choice");
    Check(KeyInput(Key.LeftAlt, up: true) && panel.Commit.IsEnabled && before == ClipboardWriter.CurrentSequence,
      "invalid quick choice must cancel pending action");
    Check(AccessibleName(panel.Commit).Contains("复制"), "readable commit name");
    panel.Search.Focus();
    var composition = new TextComposition(InputManager.Current, panel.Search, "", TextCompositionAutoComplete.Off);
    TextCompositionManager.StartComposition(composition);
    Check(!KeyInput(Key.Enter) && !KeyInput(Key.Down) && !KeyInput(Key.Delete) && !KeyInput(Key.Escape),
      "IME candidate keys stay with text box");
    TextCompositionManager.CompleteComposition(composition);
    Check(KeyInput(Key.Up) && panel.History.SelectedIndex == 0, "keys resume after composition");
    Check(panel.Commit.IsEnabled && before == ClipboardWriter.CurrentSequence, "no accidental clipboard writes");
    var abandoned = new TextComposition(InputManager.Current, panel.Search, "", TextCompositionAutoComplete.Off);
    TextCompositionManager.StartComposition(abandoned);
    panel.SettingsButton.Focus();
    panel.Search.Focus();
    Check(KeyInput(Key.Down) && panel.History.SelectedIndex == 1, "composition cleared on focus loss");
    TextCompositionManager.CompleteComposition(abandoned);
    TextCompositionManager.StartComposition(new TextComposition(InputManager.Current, panel.Search,
      "纪要", TextCompositionAutoComplete.On));
    await Until(() => panel.History.Items.Count == 1 && panel.Commit.IsEnabled, "automatic text completion");
    KeyPress(panel, Key.Escape);
    await Until(() => panel.History.Items.Count == items.Length && panel.Commit.IsEnabled, "escape after composition");
    Check(KeyInput(Key.LeftAlt, alt) && KeyInput(Key.D2, alt) && panel.History.SelectedIndex == 1, "arm quick 2");
    Check(ClipboardWriter.CurrentSequence == before, "wait for Alt release");
    Check(KeyInput(Key.LeftAlt, up: true), "release Alt");
    await Until(() => panel.Commit.IsEnabled && ClipboardWriter.CurrentSequence != before, "valid Alt quick copy");
    Check(Clipboard.GetText() == items[1].Item!.Text, "correct quick copy payload");
    before = ClipboardWriter.CurrentSequence;
    KeyPress(panel, Key.F2);
    await Until(() => panel.Preview.Editor.IsKeyboardFocused, "keyboard preview");
    var edit = new TextComposition(InputManager.Current, panel.Preview.Editor, "", TextCompositionAutoComplete.Off);
    TextCompositionManager.StartComposition(edit);
    Check(!KeyInput(Key.Enter, ctrl) && ClipboardWriter.CurrentSequence == before, "no submit while editing with IME");
    TextCompositionManager.CompleteComposition(edit);
    panel.Preview.Editor.Text = "临时编辑的模拟文字";
    Check(KeyInput(Key.Enter, ctrl), "Ctrl Enter accepts edit");
    await Until(() => ClipboardWriter.CurrentSequence != before && panel.Preview.Default.IsEnabled, "edited copy");
    Check(Clipboard.GetText() == panel.Preview.Editor.Text, "edited payload");
    await CheckSelectionCopy(panel);
    KeyPress(panel, Key.Escape);
    panel.Conceal();
    await panel.OpenAsync(false);
    Check(panel.History.Items.Count == 7 && ((ClipRow)panel.History.Items[1]).Item!.Text == items[1].Item!.Text,
      "temporary edits do not change history");
    Check(ClipRow.SourceLabel("weixin") != ClipRow.SourceLabel("WeChat") &&
      ClipRow.SourceLabel("SnippingTool") != ClipRow.SourceLabel("ScreenSketch"), "distinct filters");
    panel.History.SelectedIndex = 1;
    KeyPress(panel, Key.Delete);
    await Until(() => panel.History.Items.Count == 6 && panel.UndoButton.IsVisible, "delete and offer undo");
    Check(KeyInput(Key.Z, ctrl), "undo shortcut");
    await Until(() => panel.History.Items.Count == 7 && !panel.UndoButton.IsVisible, "record restored");
    Check(((ClipRow)panel.History.Items[1]).Item!.Text == items[1].Item!.Text, "restored content");
    Log.WriteLine("PASS mouse/Alt cancellation, composition, merge, edit, delete and undo");
  }
}
