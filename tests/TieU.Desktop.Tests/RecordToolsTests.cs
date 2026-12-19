using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Services;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  private static async Task RecordTools(MainWindow panel, HistorySession session)
  {
    uint sequence = ClipboardWriter.CurrentSequence;
    var history = panel.History;
    var store = session.Data;
    ClipRow At(int i) => (ClipRow)history.Items[i];
    Border Box(int i) => VisibleRow(history.ItemContainerGenerator.ContainerFromIndex(i));
    async Task Pick(int i)
    {
      history.SelectedIndex = i;
      history.ScrollIntoView(At(i));
      await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    async Task Menu(string label)
    {
      KeyPress(panel, Key.Apps);
      var menu = panel.CurrentMenu ?? throw new InvalidOperationException("missing menu");
      var item = menu.Items.OfType<MenuItem>().Single(x => x.Header as string == label);
      menu.IsOpen = false;
      item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
      await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    async Task Find(string word, int count)
    {
      panel.Search.Text = word;
      await Until(() => panel.Word == word && history.Items.Count == count && panel.Commit.IsEnabled, "query " + word);
      await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    }
    void NoteKey()
    {
      Check(WithModifiers(ModifierKeys.Control, new KeyEventArgs(Keyboard.PrimaryDevice,
        PresentationSource.FromVisual(panel), Environment.TickCount, Key.N)
        { RoutedEvent = Keyboard.PreviewKeyDownEvent }, panel), "note shortcut");
    }
    async Task SavePeek(string file)
    {
      await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
      var border = panel.Peek.Child;
      var frame = new RenderTargetBitmap((int)border.DesiredSize.Width, (int)border.DesiredSize.Height, 96, 96, PixelFormats.Pbgra32);
      frame.Render(border);
      var png = new PngBitmapEncoder();
      png.Frames.Add(BitmapFrame.Create(frame));
      using var stream = File.Create(Path.Combine(Folder, file + ".png"));
      png.Save(stream);
    }

    await Pick(0);
    Check(history.Items.Count == 7 && At(0).CanFold && !panel.ExpandPins.IsVisible, "initial pin group");
    long pin = At(0).Item!.Id;
    foreach (bool down in new[] { true, false })
      WithModifiers(ModifierKeys.Shift, new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, MouseButton.Left)
        { RoutedEvent = down ? UIElement.PreviewMouseLeftButtonDownEvent : UIElement.PreviewMouseLeftButtonUpEvent }, Box(0));
    Check(!panel.IsSending && ClipboardWriter.CurrentSequence == sequence, "abandoned Shift drag cannot paste");
    NoteKey();
    await Until(() => panel.NoteEditor.IsKeyboardFocused, "note input focus");
    panel.NoteEditor.Text = "本周会议";
    KeyPress(panel, Key.Enter);
    await Until(() => panel.Commit.IsEnabled && At(0).Note == "本周会议", "keyboard save note");
    await Pick(3);
    Check(At(3).IsImage, "image selected");
    long photo = At(3).Item!.Id;
    await Menu("添加备注");
    panel.NoteEditor.Text = "产品图标原稿";
    await Snap(panel, "note-editor");
    await Click(panel.NoteSave);
    await Until(() => panel.Commit.IsEnabled && At(3).Note == "产品图标原稿", "picture saved");
    await panel.ReloadAsync();
    await Until(() => !panel.Toast.IsVisible, "note saved notification disappears");
    await Snap(panel, "note-list");
    Check(At(0).AccessibleText.Contains("本周会议"), "accessibility includes note");
    await Click((Button)Box(0).FindName("CollapsePins"));
    await Until(() => panel.ExpandPins.IsVisible && history.Items.Count == 6, "fold pins");
    Check(!At(0).Pinned && panel.FoldedCount.Text == "1", "fold count");
    await Snap(panel, "pins-folded");
    panel.Conceal();
    await panel.OpenAsync(false);
    Check(panel.ExpandPins.IsVisible && (await store.Run(Preferences.Read)).PinsCollapsed, "fold survives reopen");
    await Find("本周", 1);
    Check(!panel.ExpandPins.IsVisible && At(0).Pinned && !At(0).CanFold, "pinned note found while folded");
    await Find("图标原稿", 1);
    Check(At(0).Item?.Id == photo, "image note found");
    await Snap(panel, "note-search");
    await Menu("编辑备注");
    panel.NoteEditor.Text = "不会保存";
    KeyPress(panel, Key.Escape);
    Check(panel.NoteEditor.Text.Length == 0 && At(0).Note == "产品图标原稿", "escape discards note");
    await Find("", 6);
    await Click(panel.ExpandPins);
    await Until(() => history.Items.Count == 7 && panel.Commit.IsEnabled, "expand pins");
    await Pick(3);
    var row = Box(3);
    await Task.Delay(200);
    Check(At(3).IsImage && row.IsVisible && ReferenceEquals(row.DataContext, At(3)), "expanded image row");
    panel.QueueHover(row);
    Check(!panel.Peek.IsOpen, "hover delay");
    await Until(() => panel.Peek.IsOpen && panel.PeekImage.Source != null, "image hover");
    await Task.Delay(180);
    Check(panel.Peek.IsOpen, "popup survives initial DPI event");
    Check(panel.Search.IsKeyboardFocused && panel.Peek.PlacementTarget == row, "hover without taking focus");
    await SavePeek("peek-image");
    panel.StopHover();
    Check(panel.PeekImage.Source == null && !panel.Peek.IsOpen, "release peek bitmap");
    await Pick(2);
    panel.QueueHover(Box(2));
    await Until(() => panel.Peek.IsOpen && panel.PeekText.Text.StartsWith("https://"), "link hover");
    await SavePeek("peek-text");
    await Menu("生成二维码");
    await Until(() => panel.CodePage.IsVisible && panel.CodePicture.Source != null, "QR from link");
    Check(!panel.Peek.IsOpen && panel.PeekText.Text.Length == 0, "page change clears hover");
    await Snap(panel, "offline-code");
    Check(panel.CodePicture.ActualWidth > 220 && panel.CodePicture.ActualWidth <= panel.CodeArea.ActualWidth, "code size");
    double width = panel.Width, height = panel.Height;
    panel.Width = panel.MinWidth;
    panel.Height = panel.MinHeight;
    await Snap(panel, "offline-compact");
    Check(panel.CodePicture.ActualWidth <= panel.CodeArea.ActualWidth &&
      panel.CodePicture.ActualHeight <= panel.CodeArea.ActualHeight, "compact code fits");
    KeyPress(panel, Key.Escape);
    Check(panel.CodePicture.Source == null && panel.CodeCaption.Text.Length == 0, "release code on escape");
    await Pick(3);
    NoteKey();
    panel.NoteEditor.Text = new string('测', 78) + "🌙";
    await Snap(panel, "note-compact");
    panel.NoteEditor.Clear();
    await Click(panel.NoteSave);
    await Until(() => panel.Commit.IsEnabled && !At(3).HasNote, "clear image note");
    panel.Width = width;
    panel.Height = height;
    await Click(panel.SettingsButton);
    await Click(panel.Options.HoverPreview);
    await Click(panel.Back);
    await Pick(3);
    panel.QueueHover(Box(3));
    await Task.Delay(580);
    Check(!panel.Peek.IsOpen && !(await store.Run(Preferences.Read)).HoverPreview, "disabled hover persists");
    await Click(panel.SettingsButton);
    await Click(panel.Options.HoverPreview);
    await Click(panel.Back);

    string longText = new string('示', 180) + "例";
    long extra = await store.Run(db => db.RecordText(longText, "notepad", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Id);
    await Find("示示", 1);
    panel.QueueHover(Box(0));
    await Until(() => panel.Peek.IsOpen && panel.PeekText.Text == longText, "unabridged hover text");
    await SavePeek("peek-long");
    await Menu("生成二维码");
    await Until(() => panel.ToastLabel.Text.Contains("512") && !panel.CodePage.IsVisible, "QR rejection without truncation");
    panel.QueueHover(Box(0));
    panel.Conceal();
    await Task.Delay(520);
    Check(!panel.Peek.IsOpen && panel.PeekText.Text.Length == 0 && panel.CodePicture.Source == null,
      "conceal cancels delayed hover");
    await store.Execute(db => { db.Delete(new[] { extra }); db.SetNote(pin, ""); });
    await panel.OpenAsync(false);
    Check(history.Items.Count == 7 && !At(0).HasNote && ClipboardWriter.CurrentSequence == sequence,
      "tool actions leave clipboard unchanged");
    Log.WriteLine("PASS notes, fold, hover, QR, compact view, cancellation and unchanged clipboard");
  }
}
