using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Services;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  private static async Task QuickActions(MainWindow panel, HistorySession session, List<Uri> opened)
  {
    const ModifierKeys ctrl = ModifierKeys.Control;
    var list = panel.History;
    ClipRow Row(int index) => (ClipRow)list.Items[index];
    Border Box(int index) => VisibleRow(list.ItemContainerGenerator.ContainerFromIndex(index));
    bool PressKey(Key key, ModifierKeys modifiers) => WithModifiers(modifiers,
      new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel), Environment.TickCount, key)
      { RoutedEvent = Keyboard.PreviewKeyDownEvent }, panel);
    void MouseAt(int index, MouseButton button, RoutedEvent type) => WithModifiers(ModifierKeys.None,
      new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button) { RoutedEvent = type }, Box(index));
    async Task SelectMenu(string label)
    {
      KeyPress(panel, Key.Apps);
      var menu = panel.CurrentMenu ?? throw new InvalidOperationException("menu missing");
      var action = menu.Items.OfType<MenuItem>().Single(m => m.Header as string == label);
      menu.IsOpen = false;
      action.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
      await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    }

    foreach (string bad in new[] { "file:///C:/", "javascript:void(0)", "mailto:test@example.invalid",
      @"\\server\page", "https://name@host/", "https://@host/", "http://a\" b", "https://a/\r\nb",
      "https://example.invalid/\u202eexe", "https://example.invalid\\folder", "http://", "https:///x" })
      Check(MainWindow.WebAddress(bad) == null, "invalid URL blocked");
    Check(MainWindow.WebAddress("HTTPS://example.invalid/文档?q=a%20b&v=2#x")?.Host == "example.invalid",
      "international path and query");
    Check(opened.Count == 0, "browsing records never opens a link");
    panel.Conceal();
    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var ids = new List<long>();
    string url = "https://example.invalid/" + new string('a', 350) + "?x=42&v=yes#sample";
    await session.Data.Execute(db =>
    {
      for (int i = 0; i < 68; i++)
      {
        var id = db.RecordText(i == 1 ? url : $"示例条目 {i:D2}", i % 2 == 0 ? "wordpad" : "firefox", now - i).Id;
        ids.Add(id);
        db.TogglePin(id);
      }
    });
    await panel.OpenAsync(false);
    await Until(() => list.Items.Count == 75 && panel.Commit.IsEnabled, "pin fixture");
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    uint before = ClipboardWriter.CurrentSequence;
    list.SelectedIndex = 1;
    Check(Row(1).IsLink && Row(1).Title.Length < url.Length && PressKey(Key.O, ctrl),
      "shortcut opens from a truncated preview");
    await Until(() => opened.Count == 1, "URL handler dispatched");
    await SelectMenu("打开链接");
    await Until(() => opened.Count == 2, "link menu dispatched");
    Check(opened.All(uri => uri.OriginalString == url), "use complete stored URL");
    list.SelectedIndex = 0;
    Check(!PressKey(Key.O, ctrl) && opened.Count == 2, "no hyperlink action on text");

    async Task SourceClick(int index)
    {
      var button = (Button)Box(index).FindName("SourceButton");
      await Click(button);
    }
    await SourceClick(0);
    await Until(() => list.Items.Count == 34 && panel.ActiveFilter.IsVisible, "filter by source");
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    Check(Row(1).Item?.Source == "wordpad", "source match");
    await SourceClick(1);
    await Until(() => list.Items.Count == 75 && !panel.ActiveFilter.IsVisible, "clear source");
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    MouseAt(0, MouseButton.Middle, UIElement.PreviewMouseDownEvent);
    MouseAt(1, MouseButton.Middle, UIElement.PreviewMouseUpEvent);
    Check(list.Items.Count == 75 && panel.Commit.IsEnabled, "no deletion if pointer moved to another row");
    MouseAt(0, MouseButton.Middle, UIElement.PreviewMouseDownEvent);
    MouseAt(0, MouseButton.Middle, UIElement.PreviewMouseUpEvent);
    await Until(() => list.Items.Count == 74 && panel.UndoButton.IsVisible, "middle delete");
    await Click(panel.UndoButton);
    await Until(() => list.Items.Count == 75 && !panel.UndoButton.IsVisible, "undo middle delete");
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);

    Point Target(int i) => Box(i).TranslatePoint(new Point(22, Box(i).ActualHeight - 8), list);
    MouseAt(0, MouseButton.Left, UIElement.PreviewMouseLeftButtonDownEvent);
    panel.TrackPin(Target(1));
    Check(panel.DropLine.IsVisible, $"drag cue {list.SelectedIndex} to {Target(1)} on {list.InputHitTest(Target(1))?.GetType().Name}");
    await Snap(panel, "pin-drag");
    KeyPress(panel, Key.Escape);
    Check(!panel.DropLine.IsVisible && Row(0).Item!.Id == ids[0] && !list.IsMouseCaptured, "cancel drag");
    MouseAt(0, MouseButton.Left, UIElement.PreviewMouseLeftButtonDownEvent);
    panel.TrackPin(Target(1));
    var gutter = Box(1).TranslatePoint(new Point(22, Box(1).ActualHeight + 2), list);
    panel.TrackPin(gutter);
    Check(panel.DropLine.IsVisible, "accept the gap between cards");
    panel.FinishPin(gutter);
    await Until(() => list.SelectedIndex == 1 && Row(1).Item?.Id == ids[0], "drag after next");
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    await SelectMenu("上移置顶记录");
    await Until(() => list.SelectedIndex == 0 && Row(0).Item?.Id == ids[0], "menu reorder");
    Check(PressKey(Key.Down, ctrl | ModifierKeys.Shift), "keyboard move down");
    await Until(() => list.SelectedIndex == 1 && Row(1).Item?.Id == ids[0], "keyboard reorder");
    await panel.ReloadAsync(63);
    Check(PressKey(Key.Down, ctrl | ModifierKeys.Shift), "reorder across virtual page");
    await Until(() => list.SelectedIndex == 64 && Row(64).Item?.Id == ids[63], "page order retained");
    await Until(() => panel.BackToTop.IsVisible, "return arrow available");
    double width = panel.Width;
    panel.Width = panel.MinWidth;
    panel.Refresh.Visibility = Visibility.Visible;
    await Snap(panel, "top-compact");
    var tab = (RadioButton)panel.Tabs.Children[4];
    Check(tab.TranslatePoint(new Point(tab.ActualWidth, 0), panel.Refresh).X <= 1,
      "tabs fit alongside refresh and return arrow");
    await Click(panel.BackToTop);
    await Until(() => list.SelectedIndex == 0 && !panel.BackToTop.IsVisible, "return arrow at top");
    panel.Width = width;
    Check(ClipboardWriter.CurrentSequence == before, "navigation never changes the clipboard");
    panel.Conceal();
    await session.Data.Execute(db => db.Delete(ids));
    await panel.OpenAsync(false);
    await Until(() => list.Items.Count == 7 && panel.Commit.IsEnabled, "clean history for other scenarios");
    Log.WriteLine("PASS link handoff, source, middle delete, drag/cancel, reorder and scroll to top");
  }
}
