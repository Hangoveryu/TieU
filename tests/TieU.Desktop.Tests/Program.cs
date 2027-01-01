using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Services;
using TieU.Desktop.Themes;
using TieU.Storage;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  [DllImport("user32.dll")] private static extern IntPtr GetProcessWindowStation();
  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int size, out int needed);
  private static StreamWriter Log = null!;
  private static string Folder = null!;
  private static int _checks;

  [STAThread]
  private static int Main(string[] args)
  {
    if (args.Length == 1 && args[0] == "--hotkey-panel") return LiveHotkey();
    if (args.Length == 1 && args[0] == "--alt-c-panel") return LiveHotkey("Alt+C");
    if (args.Length == 1 && args[0] == "--win-v-panel") return LiveHotkey("Win+V");
    if (args.Length == 1 && args[0] == "--hotkey-target") return HotkeyTarget();
    var name = new StringBuilder(128);
    if (!GetUserObjectInformation(GetProcessWindowStation(), 2, name, name.Capacity * 2, out _) ||
      name.Length != 40 || !name.ToString().StartsWith("TieULab-", StringComparison.Ordinal) ||
      !Guid.TryParseExact(name.ToString().Substring(8), "N", out _) ||
      name + @"\Synthetic" != Environment.GetEnvironmentVariable("TIEU_DESKTOP"))
    {
      Console.Error.WriteLine("Run python -X utf8 tools/windows-lab/panel.py instead.");
      return 2;
    }
    Folder = Path.Combine(Environment.CurrentDirectory, "out", "lab", name.ToString());
    bool resumeCompanion = args.Length == 1 && args[0] == "--resume-companion";
    string suffix = resumeCompanion ? "-resume-" + Guid.NewGuid().ToString("N") : "";
    using var log = new StreamWriter(new FileStream(Folder + suffix + ".log", FileMode.CreateNew, FileAccess.Write, FileShare.Read))
      { AutoFlush = true };
    Log = log;
    Log.WriteLine(Folder);
    int code = 1;
    try
    {
      if (args.Length == 2 && args[0] == "--soak" && int.TryParse(args[1], out int minutes) && minutes is >= 1 and <= 720)
        return RunSoak(minutes);
      if (args.Length == 2 && args[0] == "--scale" && int.TryParse(args[1], out int count) &&
          count is 100 or 1000 or 10000 or 100000)
        return RunScale(count);
      bool syncCheck = args.Length == 1 && args[0] == "--sync-check";
      bool idleCheck = args.Length == 1 && args[0] == "--idle-check";
      bool companion = resumeCompanion || (args.Length == 1 && args[0] == "--companion");
      bool phoneTrial = args.Length == 1 && args[0] == "--device-trial";
      if (args.Length != 0 && !syncCheck && !idleCheck && !companion && !phoneTrial) return 2;
      var app = CreateApplication();
      app.DispatcherUnhandledException += (_, e) =>
      {
        Log.WriteLine("Dispatcher exception " + e.Exception);
        e.Handled = true;
        app.Shutdown(1);
      };
      _ = app.Dispatcher.BeginInvoke(new Action(async () =>
      {
        try
        {
          if (syncCheck) await RunLanChecks();
          else if (idleCheck) await RunIdleCheck();
          else if (phoneTrial) await DeviceTrial();
          else if (companion) await RunCompanion(resumeCompanion);
          else await Run();
          Log.WriteLine("PASS " + _checks);
          code = 0;
        }
        catch (Exception ex) { Log.WriteLine(ex); }
        finally { app.Shutdown(code); }
      }));
      return app.Run();
    }
    catch (Exception e) { Log.WriteLine(e); return 1; }
  }

  private static Application CreateApplication()
  {
    var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
    foreach (string dictionary in new[] { "Icons", "Controls" })
      app.Resources.MergedDictionaries.Add(new ResourceDictionary
        { Source = new Uri("/TieU;component/Themes/" + dictionary + ".xaml", UriKind.Relative) });
    app.Resources.Add("Visible", new BooleanToVisibilityConverter());
    return app;
  }

  private static void Check(bool test, string why)
  {
    if (!test) throw new InvalidOperationException(why);
    ++_checks;
  }

  private static async Task Until(Func<bool> test, string why)
  {
    var timer = Stopwatch.StartNew();
    while (!test() && timer.ElapsedMilliseconds < 3000) await Task.Delay(20);
    Check(test(), why);
  }

  private static async Task Click(ButtonBase button)
  {
    Check(button.IsEnabled && button.IsVisible, "button unavailable " + button.Name);
    if (button is RadioButton radio) radio.IsChecked = true;
    else if (button is CheckBox toggle) toggle.IsChecked = toggle.IsChecked != true;
    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
  }

  private static void KeyPress(MainWindow panel, Key key, bool up = false)
  {
    var input = new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(panel), Environment.TickCount, key)
      { RoutedEvent = up ? Keyboard.PreviewKeyUpEvent : Keyboard.PreviewKeyDownEvent };
    var modifiers = !up && (key is Key.LeftAlt or Key.RightAlt) ? ModifierKeys.Alt : ModifierKeys.None;
    Check(WithModifiers(modifiers, input, panel), $"key {key}, up={up}, hints={panel.AltHints}");
  }

  private static async Task Snap(MainWindow panel, string label, double scale = 1)
  {
    await Task.Delay(160);
    await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
    panel.UpdateLayout();
    Check(panel.IsVisible, "not showing " + label);
    var visual = panel.WindowFrame;
    int width = (int)Math.Round(visual.ActualWidth * scale);
    int height = (int)Math.Round(visual.ActualHeight * scale);
    Check(width > 290 && height > 320, "incorrect size " + width + " × " + height);
    var buffer = new RenderTargetBitmap(width, height, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
    buffer.Render(visual);
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(buffer));
    using var stream = File.Create(Path.Combine(Folder, label + ".png"));
    encoder.Save(stream);
    Log.WriteLine(label + " " + width + "x" + height);
    CheckFramePixels(panel, buffer, label, scale);
  }

  private static async Task Run()
  {
    var files = new AppFiles(Folder, true);
    using var data = new StoreQueue(files.Database);
    var options = await data.Ready;
    Check(options.Theme == "system" && options.ThemePreset == "sky", "default appearance for an empty profile");
    options.Theme = "light";
    Palette.Apply(options.Theme, options.ThemePreset);
    using var session = new HistorySession(files, data, options);
    var openedLinks = new List<Uri>();
    var panel = new MainWindow(session, openWeb: openedLinks.Add);
    session.OptionsChanged += () =>
    {
      Palette.Apply(options.Theme, options.ThemePreset);
      panel.RefreshTheme();
    };
    await panel.OpenAsync(false);
    await Snap(panel, "empty");
    Check(panel.Empty.IsVisible && panel.History.Items.Count == 0, "empty screen");
    var icon = ImageCodec.FromPng(File.ReadAllBytes(@"assets\tieu-2\icon-256.png"));
    var image = new ImagePayload(icon.Png, icon.Thumbnail, icon.Width, icon.Height);
    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    await data.Execute(db =>
    {
      db.TogglePin(db.RecordText("周四 14:30  ·  产品设计评审", "Weixin", now - 98000000).Id);
      db.RecordText("项目排期表  ·  12 月第三周", "Excel", now - 113000000);
      db.RecordText("  第一行\r\n\t第二行 😀  ", "notepad", now - 9400000);
      db.RecordText("最重要的事情是尽早看到可运行的版本，再决定哪些细节值得继续打磨。", "winword", now - 2000000);
      db.RecordImage(image, "SnippingTool", now - 605000);
      db.RecordText("https://learn.microsoft.com/windows/apps/design/", "msedge", now - 127000);
      db.RecordText("我把会议纪要整理好了，请查收。", "weixin", now - 7000);
    });
    await panel.ReloadAsync();
    await Snap(panel, "list");
    CheckWindowRegion(panel);
    VerifyRows(panel);
    Check(panel.History.Items.Count == 7 && panel.History.SelectedIndex == 0, "data loaded");
    Check(panel.Commit.IsEnabled && panel.Destination.Text == "仅复制", "safe tray mode");
    KeyPress(panel, Key.LeftAlt);
    await Snap(panel, "digits");
    KeyPress(panel, Key.LeftAlt, true);
    panel.Search.Text = "设计";
    await Until(() => panel.Word == "设计", "search");
    await Snap(panel, "search");
    Check(panel.History.Items.Count == 1, "one search result");
    panel.Search.Text = "不匹配 <script>";
    await Until(() => panel.History.Items.Count == 0, "no match");
    await Snap(panel, "none");
    await Click(panel.EmptyAction);
    await Until(() => panel.History.Items.Count == 7, "clear search");
    panel.History.SelectedIndex = 1;
    await Click(panel.PreviewButton);
    await Until(() => panel.Preview.IsVisible, "open preview");
    await Snap(panel, "preview");
    Check(panel.Preview.Editor.IsKeyboardFocused, "first preview focus");
    Check(panel.Preview.Editor.Text.StartsWith("我把"), "preview selection");
    panel.Preview.Editor.AppendText(" 明天见！");
    Check(panel.Preview.Revert.IsEnabled, "can revert");
    await Click(panel.Preview.Revert);
    await Click(panel.Back);
    Check(panel.Preview.Editor.Text == "" && panel.History.SelectedIndex == 1, "clear editorial state");
    panel.History.SelectedIndex = 3;
    await Click(panel.PreviewButton);
    await Until(() => panel.Preview.Picture.Source != null, "open image preview");
    await Snap(panel, "photo");
    Check(panel.Preview.Scroller.IsKeyboardFocused, "first picture focus");
    await Click(panel.Back);
    Check(panel.Preview.Picture.Source == null, "release preview");
    await RecordTools(panel, session);
    await DragExportTests(panel, session);
    await Click(panel.SettingsButton);
    var settings = panel.Options;
    await Snap(panel, "general");
    Check(settings.GeneralTab.IsKeyboardFocused, "first settings focus");
    Check(options.Shortcut == "Alt+C" && settings.Shortcut.Content as string == "Alt+C" &&
      !options.UseWinV && settings.UseWinV.IsChecked == false, "default Alt+C, system shortcut off");
    Check(!settings.Startup.IsEnabled, "no portable auto-start");
    await Click(settings.PrivacyTab);
    await Snap(panel, "privacy");
    await Click(settings.Pause);
    await Until(() => options.IsPaused, "pause now");
    await Click(settings.DataTab);
    await Snap(panel, "data");
    await Click(settings.HelpTab);
    await Snap(panel, "keys");
    await Click(settings.GeneralTab);
    await Click(settings.NightTheme);
    await Until(() => Palette.Dark, "dark mode");
    await Snap(panel, "night-settings");
    await Click(panel.Back);
    await Snap(panel, "paused");
    await Click(panel.BannerAction);
    await Until(() => !options.IsPaused, "resume");
    await Snap(panel, "night");
    VerifyRows(panel);
    await ThemeTests(panel, session);
    panel.Width = panel.MinWidth;
    panel.Height = panel.MinHeight;
    await Snap(panel, "compact");
    CheckWindowRegion(panel);
    panel.Width = 470;
    panel.Height = 695;
    await Snap(panel, "enlarged", 1.5);
    CheckWindowRegion(panel);
    await Click(panel.Fix);
    Check(panel.Topmost, "fixed");
    await Click(panel.Fix);
    Check(!panel.Topmost, "release");
    await Click(panel.HideButton);
    Check(!panel.IsVisible && panel.History.Items.Count == 0, "hide releases content");
    await panel.OpenAsync(false);
    Check(panel.History.SelectedIndex == 0, "reopen at top");
    // Private stations can reject RegisterHotKey. Exercise restoration after the normal UI captures.
    await Click(panel.SettingsButton);
    await Click(settings.GeneralTab);
    await Click(settings.UseWinV);
    await Until(() => settings.UseWinV.IsEnabled, "Win+V switch settled");
    Check(options.UseWinV && session.HotKey.WinVActive && session.HotKey.Current == "Win+V" &&
      !settings.Shortcut.IsEnabled && settings.Shortcut.Content as string == "Win+V", "Win+V native hook enabled");
    Check((await data.Run(Preferences.Read)).UseWinV, "Win+V preference persisted");
    await Snap(panel, "win-v");
    await Click(settings.UseWinV);
    await Until(() => settings.UseWinV.IsEnabled, "release Win+V");
    Check(!session.HotKey.WinVActive && !options.UseWinV && settings.Shortcut.IsEnabled &&
      settings.Shortcut.Content as string == "Alt+C" && !(await data.Run(Preferences.Read)).UseWinV,
      "system key released and normal shortcut selected");
    Check(session.HotKey.Current == "Alt+C" || (session.HotKey.Current == null &&
      session.ShortcutError != null && settings.ShortcutHelp.Text == session.ShortcutError), "restored or visible conflict");
    await Click(panel.Back);
    await Regression(panel, session);
    await Interactions(panel);
    await QuickActions(panel, session, openedLinks);
    await FloatingImages(panel);
    OfflineQrTests();
    await CommitTests(panel, session);
    await OptionsTests(panel, session);
    await PrivacyTests(panel, session);
    panel.Release();
    panel.Close();
    await data.CloseAsync();
  }
}
