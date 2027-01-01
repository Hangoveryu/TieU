using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TieU.Desktop.Services;
using TieU.Desktop.Themes;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  private static async Task ThemeTests(MainWindow panel, HistorySession session)
  {
    var settings = panel.Options;
    var prefs = session.Preferences;
    var presets = new (string Key, string Name, RadioButton Button)[]
    {
      ("sky", "晴空蓝", settings.SkyPreset), ("ink", "素墨", settings.InkPreset),
      ("wheat", "麦穗纸", settings.WheatPreset), ("pine", "松间", settings.PinePreset),
      ("polar", "极夜", settings.PolarPreset), ("peach", "桃汽", settings.PeachPreset)
    };
    var selected = panel.History.SelectedIndex;
    panel.History.SelectedIndex = 0;
    var first = panel.History.SelectedItem;
    var accents = new HashSet<Color>();

    async Task Picker()
    {
      await Click(panel.SettingsButton);
      settings.Scroller.ScrollToBottom();
      await Dispatcher.Yield(DispatcherPriority.ContextIdle);
      settings.ResetPreset.BringIntoView();
      await Dispatcher.Yield(DispatcherPriority.ContextIdle);
      panel.UpdateLayout();
    }

    void CheckTiles()
    {
      foreach (var (_, name, button) in presets)
      {
        var origin = button.TranslatePoint(new Point(), settings.Scroller);
        Check(button.IsVisible && button.Focusable && AccessibleName(button).Contains(name),
          "accessible preset " + name);
        Check(button.ActualWidth >= 60 && button.ActualHeight >= 40 &&
          origin.X >= -1 && origin.X + button.ActualWidth <= settings.Scroller.ViewportWidth + 1 &&
          origin.Y >= -1 && origin.Y + button.ActualHeight <= settings.Scroller.ViewportHeight + 1,
          $"preset outside viewport {name} at {origin} in {settings.Scroller.ViewportWidth}x{settings.Scroller.ViewportHeight}");
        if (SystemParameters.HighContrast) continue;
        var art = button.Template.FindName("Artwork", button) as Border;
        Check(art?.Background is ImageBrush { ImageSource: BitmapSource { PixelWidth: > 0, PixelHeight: > 0 } },
          "packaged preview " + name);
        var mini = (Border)button.Template.FindName("Mini", button);
        Check(mini.Background == (Brush)button.FindResource(Palette.Dark ? "NightSamplePaper" : "SamplePaper"),
          "preview follows appearance " + name);
      }
    }

    foreach (var (mode, switcher) in new[] { ("light", settings.DayTheme), ("dark", settings.NightTheme) })
    {
      await Picker();
      string previous = prefs.ThemePreset;
      await Click(switcher);
      Check(Palette.Dark == (mode == "dark") && prefs.ThemePreset == previous, "mode keeps preset");
      CheckTiles();
      foreach (var (key, _, button) in presets)
      {
        if (!settings.IsVisible) await Picker();
        await Click(button);
        var saved = await session.Data.Run(Preferences.Read);
        Check(saved.Theme == mode && saved.ThemePreset == key && prefs.Theme == mode && prefs.ThemePreset == key,
          "saved appearance " + key + "/" + mode);
        Check(switcher.IsChecked == true && button.IsChecked == true &&
          presets.Count(p => p.Button.IsChecked == true) == 1, "exactly one preset selected");
        Check((bool)panel.FindResource("ThemeDark") == (mode == "dark"), "live thumbnail mode");
        if (key == (mode == "dark" ? "polar" : "sky")) await Snap(panel, "theme-picker-" + mode);
        await Click(panel.Back);
        await Snap(panel, "theme-" + key + "-" + mode);
        Check(panel.History.Items.Count == 7 && panel.History.SelectedItem == first &&
          panel.Commit.IsEnabled && panel.Destination.Text == "仅复制", "switch keeps current record and action");
        var row = VisibleRow(panel.History.ItemContainerGenerator.ContainerFromIndex(0));
        Check(row.CornerRadius == (CornerRadius)panel.FindResource("RowRadius") &&
          row.Background == (Brush)panel.FindResource("Selection"), "existing row follows theme");
        if (!SystemParameters.HighContrast)
        {
          Check(accents.Add(((SolidColorBrush)panel.FindResource("Accent")).Color), "distinct live accent " + key);
          Check(Contrast(panel, "SelectedBookmark", "Selection") >= 3, "bookmark contrast " + key + "/" + mode);
          Check(Contrast(panel, "Ink", "RowFill") >= 4.5 && Contrast(panel, "SelectionInk", "Selection") >= 4.5,
            "readable text " + key + "/" + mode);
          foreach (var (fg, bg) in new[] { ("SelectedMeta", "Selection"), ("Muted", "RowFill"),
            ("Muted", "Hover"), ("LinkInk", "RowFill"), ("LinkInk", "Hover"), ("MatchInk", "Highlight"),
            ("WhiteInk", "Primary"), ("NoteText", "Note"), ("ToastInk", "Toast"), ("Danger", "Paper") })
            Check(Contrast(panel, fg, bg) >= 4.5, $"contrast {fg}/{bg} in {key}/{mode}");
        }
      }
    }

    // The same startup reader must recover a non-default pair after the store is reopened.
    string snapshot = Path.Combine(Folder, "theme-snapshot.sqlite3");
    await session.Data.Execute(db => db.Backup(snapshot));
    using (var reopened = new StoreQueue(snapshot))
      Check(await reopened.Ready is { Theme: "dark", ThemePreset: "peach" }, "reopen non-default appearance");

    panel.Width = panel.MinWidth;
    panel.Height = panel.MinHeight;
    await Picker();
    CheckTiles();
    Check(settings.PinePreset.Focus(), "keyboard focus on compact preset");
    foreach (var routed in new[] { Keyboard.KeyDownEvent, Keyboard.KeyUpEvent })
      WithModifiers(ModifierKeys.None, new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel),
        Environment.TickCount, Key.Space) { RoutedEvent = routed }, settings.PinePreset);
    Check((await session.Data.Run(Preferences.Read)).ThemePreset == "pine", "Space selects focused preset");
    foreach (var (key, target) in new[] { (Key.Up, settings.SkyPreset), (Key.Right, settings.InkPreset),
      (Key.Down, settings.PolarPreset), (Key.Left, settings.PinePreset) })
    {
      var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel),
        Environment.TickCount, key) { RoutedEvent = Keyboard.PreviewKeyDownEvent };
      WithModifiers(ModifierKeys.None, input, (UIElement)Keyboard.FocusedElement);
      Check(input.Handled && target.IsKeyboardFocused && target.IsChecked == true &&
        prefs.ThemePreset == (string)target.Tag, "rapid preset navigation " + key);
    }
    Check((await session.Data.Run(Preferences.Read)).ThemePreset == "pine", "last rapid choice persists");
    await Snap(panel, "theme-picker-compact");
    await Snap(panel, "theme-picker-125", 1.25);
    // Exercise the resource override without changing the user's Windows settings.
    Palette.ApplyColors("pine", dark: true, high: true);
    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    Check(panel.FindResource("Selection") == SystemColors.HighlightBrush &&
      panel.FindResource("SelectedMeta") == SystemColors.HighlightTextBrush &&
      panel.FindResource("MatchInk") == SystemColors.HighlightTextBrush &&
      panel.FindResource("SelectionInk") == SystemColors.HighlightTextBrush, "system highlight text");
    Check(settings.PinePreset.IsChecked == true &&
      settings.PinePreset.Template.FindName("Artwork", settings.PinePreset) is Border { Visibility: Visibility.Hidden },
      "high contrast hides art and retains choice");
    Palette.Apply(prefs.Theme, prefs.ThemePreset);
    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    CheckTiles();
    Check(prefs.ThemePreset == "pine" && (SystemParameters.HighContrast ||
      (CornerRadius)panel.FindResource("RowRadius") == new CornerRadius(12)), "restore chosen preset");
    await Click(panel.Back);
    await Snap(panel, "theme-compact");
    await Snap(panel, "theme-compact-200", 2);
    await Picker();
    await Click(settings.SystemTheme);
    Check((await session.Data.Run(Preferences.Read)) is { Theme: "system", ThemePreset: "pine" },
      "follow system independently of preset");
    await Click(settings.ResetPreset);
    Check((await session.Data.Run(Preferences.Read)) is { Theme: "system", ThemePreset: "sky" } &&
      settings.SkyPreset.IsChecked == true, "reset keeps system mode");
    await Click(settings.NightTheme);
    await Click(panel.Back);
    panel.History.SelectedIndex = selected;
    Log.WriteLine("PASS six presets, independent modes, WPF resources, compact keyboard choice and store reopen");
  }

  private static double Contrast(MainWindow panel, string foreground, string background)
  {
    // WPF exposes linear-light sRGB components in ScR, ScG and ScB.
    double Luminance(string resource)
    {
      var c = ((SolidColorBrush)panel.FindResource(resource)).Color;
      return .2126 * c.ScR + .7152 * c.ScG + .0722 * c.ScB;
    }
    double a = Luminance(foreground), b = Luminance(background);
    return (Math.Max(a, b) + .05) / (Math.Min(a, b) + .05);
  }
}
