using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Services;
using TieU.Desktop.Themes;
using TieU.Storage;

namespace TieU.Desktop.Tests;

internal static class Program
{
  [DllImport("user32.dll")]
  private static extern IntPtr GetProcessWindowStation();
  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int size, out int needed);

  private static string Root = null!;
  private static StreamWriter Log = null!;
  private static int Checks;
  private const string Duplicate = "追溯 · 旧库置顶 ✨";
  private const string LocalOnly = "仅保存在本机的合成记录";
  private static string Old => Path.Combine(Root, "old", "clipboard.db");
  private static string Input(string name) => Path.Combine(Root, "inputs", name, "clipboard.db");
  private static string Output(string name) => Path.Combine(Root, "dest", name);

  [STAThread]
  private static int Main()
  {
    var station = new StringBuilder(128);
    string? token = Environment.GetEnvironmentVariable("TIEU_MIGRATION_ID");
    if (!Guid.TryParseExact(token, "N", out _) ||
        !GetUserObjectInformation(GetProcessWindowStation(), 2, station, station.Capacity * 2, out _) ||
        station.Length != 40 || !station.ToString().StartsWith("TieULab-", StringComparison.Ordinal) ||
        !Guid.TryParseExact(station.ToString().Substring(8), "N", out _) ||
        station + @"\Synthetic" != Environment.GetEnvironmentVariable("TIEU_DESKTOP")) return 2;
    Root = Path.Combine(Environment.CurrentDirectory, "out", "reviews", "migration", token!);
    string bin = Path.Combine(Root, "portable");
    if (Path.GetFullPath(bin) != AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\') ||
        File.ReadAllText(Path.Combine(bin, "portable.flag")) != token ||
        File.ReadAllText(Path.Combine(Root, "isolation.txt")) != token ||
        Directory.Exists(Path.Combine(Root, "dest"))) return 3;
    using var log = new StreamWriter(new FileStream(Path.Combine(Root, "checks.txt"),
      FileMode.CreateNew, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
    Log = log;
    try
    {
      var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
      foreach (string dictionary in new[] { "Icons", "Controls" })
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
          { Source = new Uri("/TieU;component/Themes/" + dictionary + ".xaml", UriKind.Relative) });
      app.Resources.Add("Visible", new BooleanToVisibilityConverter());
      app.DispatcherUnhandledException += (_, e) =>
      {
        Log.WriteLine("dispatcher " + e.Exception.GetType().Name);
        e.Handled = true;
        app.Shutdown(1);
      };
      _ = app.Dispatcher.BeginInvoke(new Action(async () =>
      {
        int result = 1;
        try
        {
          await Exercise();
          Log.WriteLine("PASS " + Checks);
          result = 0;
        }
        catch (Exception e) { Log.WriteLine("unexpected " + e.GetType().Name); }
        finally { app.Shutdown(result); }
      }));
      return app.Run();
    }
    catch (Exception e) { Log.WriteLine("launch " + e.GetType().Name); return 1; }
  }

  private static void Check(bool ok, string code)
  {
    if (!ok)
    {
      Log.WriteLine("failed " + code);
      throw new InvalidOperationException(code);
    }
    Checks++;
  }

  private static async Task Until(Func<bool> condition, string code)
  {
    var timer = Stopwatch.StartNew();
    while (!condition() && timer.ElapsedMilliseconds < 6000) await Task.Delay(20);
    Check(condition(), code);
  }

  private static async Task Click(ButtonBase button)
  {
    Check(button.IsVisible && button.IsEnabled, "button available " + button.Name);
    if (button is RadioButton radio) radio.IsChecked = true;
    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
  }

  private static ImagePayload Png(int number)
  {
    var bytes = File.ReadAllBytes(Path.Combine(Root, "samples", number + ".png"));
    var image = ImageCodec.FromPng(bytes);
    return new ImagePayload(image.Png, image.Thumbnail, image.Width, image.Height);
  }

  private static int BackupCount(AppFiles files) =>
    Directory.Exists(files.Backups) ? Directory.GetFiles(files.Backups, "*.sqlite3").Length : 0;

  private static async Task<ImportResult> Import(HistorySession session, string source, string label)
  {
    int before = BackupCount(session.Files);
    var timer = Stopwatch.StartNew();
    var outcome = await session.ImportAsync(source);
    timer.Stop();
    Check(BackupCount(session.Files) == before + 1 && !session.Busy, "backup and completion");
    Log.WriteLine($"import {label} {outcome.Added} {outcome.Merged} {outcome.Images} {outcome.Settings} {timer.ElapsedMilliseconds}");
    return outcome;
  }

  private static async Task EmptyWithUi()
  {
    Log.WriteLine("scenario fresh");
    var files = new AppFiles(Output("fresh"), true);
    using var data = new StoreQueue(files.Database);
    var prefs = await data.Ready;
    Check(prefs.Days == 5 && prefs.Theme == "system", "initial options");
    Palette.Apply("light");
    using var session = new HistorySession(files, data, prefs);
    session.OptionsChanged += () => Palette.Apply(session.Preferences.Theme);
    var panel = new MainWindow(session);
    await panel.OpenAsync(false);
    Check(panel.Empty.IsVisible && panel.History.Items.Count == 0, "empty list");
    await Click(panel.SettingsButton);
    var view = panel.Options;
    Check(view.IsVisible && !view.Startup.IsEnabled && view.Startup.IsChecked == false, "portable startup");
    await Click(view.DataTab);
    Check(view.ImportButton.IsVisible && view.ImportButton.IsEnabled && view.Five.IsChecked == true, "data tab");

    // The native file picker and confirmation are intentionally bypassed. The same session, image
    // decoder, backup and reload paths as the settings command run against this fixed synthetic file.
    var first = await Import(session, Old, "fresh");
    Check(first.IsLegacy && first.Added == 8 && first.Images == 2 && first.Merged == 0 && first.Settings == 2,
      "first import counts");
    await panel.ReloadAsync();
    Check(view.One.IsChecked == true && view.NightTheme.IsChecked == true && prefs.Days == 1 &&
      prefs.Theme == "dark", "live settings");
    Check(view.Protection.IsChecked == true && view.Startup.IsChecked == false && !view.Startup.IsEnabled &&
      (string)view.Shortcut.Content == Preferences.DefaultKey, "settings whitelist");
    await Click(panel.Back);
    await Until(() => panel.History.Items.Count == 8 && panel.History.Items.Cast<ClipRow>().All(r => r.Ready),
      "history count");
    var visible = panel.History.Items.Cast<ClipRow>().ToArray();
    Check(visible.Take(2).All(r => r.Pinned) && visible.Skip(2).All(r => !r.Pinned), "pin order");
    Check(visible.Count(r => r.IsLink) == 1 && visible.Count(r => r.IsImage) == 2, "link and image types");
    foreach (var image in visible.Where(row => row.IsImage))
      await Until(() => image.Thumbnail != null && !image.MissingThumbnail, "thumbnail from WPF");
    panel.History.SelectedIndex = Array.FindIndex(visible, r => r.Item!.Id == 7);
    await Click(panel.PreviewButton);
    await Until(() => panel.Preview.Picture.Source is BitmapSource bitmap &&
      bitmap.PixelWidth == 480 && bitmap.PixelHeight == 270, "original image preview");
    await Click(panel.Back);
    panel.Search.Text = "末尾标记";
    await Until(() => panel.History.Items.Count == 1 && panel.History.Items[0] is ClipRow row &&
      row.Item?.Id == 5, "long text search");
    await Click(panel.PreviewButton);
    await Until(() => panel.Preview.Editor.Text.Length > 900 && panel.Preview.Editor.Text.EndsWith("末尾标记",
      StringComparison.Ordinal), "long text full preview");
    await Click(panel.Back);
    panel.Search.Text = "";
    await Until(() => panel.History.Items.Count == 8, "reset search");
    await Click(panel.SettingsButton);
    await Click(view.DataTab);
    var second = await Import(session, Input("relocated"), "repeat");
    Check(second.Added == 0 && second.Merged == 8 && second.Images == 2 && second.Settings == 0, "idempotent");
    await panel.ReloadAsync();
    await Click(view.BackupButton);
    await Until(() => view.IsEnabled && view.DataProgress.Text.StartsWith("已备份", StringComparison.Ordinal),
      "manual backup feedback");
    Check(BackupCount(files) == 3, "one backup per import and one manual");
    panel.Release();
    panel.Close();
    await data.CloseAsync();
  }

  private static async Task Populate(string name)
  {
    Log.WriteLine("scenario " + name);
    var files = new AppFiles(Output(name), true);
    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    bool merge = name == "merge";
    if (merge || name == "implicit")
    {
      using var before = new ClipStore(files.Database);
      before.RecordText(LocalOnly, "LocalNotes", now);
      if (merge)
      {
        before.RecordText(Duplicate, "LocalNotes", now + 1);
        before.TogglePin(before.RecordImage(Png(1), "LocalShot", now - 3600000).Id);
        before.RecordImage(Png(3), "LocalShot", now);
        before.SetSetting("theme", "light");
        before.SetSetting("retention_days", "5");
        before.SetSetting("shortcut", "Ctrl+Alt+K");
        before.SetSetting("pause_until", long.MaxValue.ToString());
        before.SetSetting("paste", "0");
        before.SetSetting("excluded", "LocalOnly");
      }
    }
    using var data = new StoreQueue(files.Database);
    var prefs = await data.Ready;
    using var session = new HistorySession(files, data, prefs);
    string input = name switch
    {
      "restore" => Directory.GetFiles(Path.Combine(Output("fresh"), "Backups"), "*手动*.sqlite3").Single(),
      "relocated" => Input("relocated"),
      "expired" => Input("expired"),
      _ => Old
    };
    var result = await Import(session, input, name);
    Check(result.IsLegacy == (name != "restore") && result.Images == 2, "source type");
    Check(result.Added == (merge ? 6 : 8) && result.Merged == (merge ? 2 : 0), "merge counts");
    Check(result.Settings == (merge ? 0 : name == "implicit" ? 1 : 2), "setting counts");
    Check(prefs.Days == (merge || name == "implicit" ? 5 : 1) && prefs.Theme == (merge ? "light" : "dark"),
      "retention and theme");
    if (merge)
    {
      Check(prefs.IsPaused && !prefs.AutoPaste && prefs.Excluded == "LocalOnly" && prefs.Shortcut == "Ctrl+Alt+K",
        "preserve local preferences");
      var duplicate = await data.Run(s => s.Find(new ClipQuery { Text = "追溯" }).Single());
      Check(duplicate.Source == "LocalNotes" && duplicate.Pinned && duplicate.CreatedAt == now + 1,
        "newer local text and old pin");
    }
    if (name == "expired")
    {
      await session.CleanAsync();
      Check(await data.Run(s => s.Count(new ClipQuery()) == 7 && s.Get(1)?.Pinned == true && s.Get(2) == null),
        "cleanup preserves pin");
    }
    await data.CloseAsync();
  }

  private static async Task Reject(string name)
  {
    Log.WriteLine("scenario " + name);
    var files = new AppFiles(Output(name), true);
    using var data = new StoreQueue(files.Database);
    using var session = new HistorySession(files, data, await data.Ready);
    await data.Execute(s => s.RecordText(LocalOnly, "LocalNotes", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));
    bool blocked = name == "blocked";
    if (blocked) File.WriteAllText(files.Backups, "synthetic file blocks directory");
    string input = blocked ? Old : Input(name);
    Exception? failed = null;
    if (name is "missing" or "oversize" or "badcrc")
    {
      // Invoke the same guarded settings action, keeping the OS picker and native dialogs out of this lab.
      var panel = new MainWindow(session);
      await panel.OpenAsync(false, settings: true);
      var view = panel.Options;
      await Until(() => panel.IsVisible && view.IsVisible && view.DataTab.IsVisible, "settings page visible");
      await Click(view.DataTab);
      var run = view.GetType().GetMethod("RunFileAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
      Func<Task<string>> operation = async () =>
      {
        try { await session.ImportAsync(input); return "unexpected success"; }
        catch (Exception e) { failed = e; throw; }
      };
      await (Task)run.Invoke(view, new object[] { "测试", operation })!;
      Check(view.IsEnabled && view.ImportButton.IsEnabled && view.DataProgress.IsVisible &&
        view.DataProgress.Text.Length > 5 && view.DataProgress.Text != "unexpected success", "visible import error");
      Check(!view.DataProgress.Text.Contains(Root) && !view.DataProgress.Text.Contains(LocalOnly), "no sensitive UI error");
      if (File.Exists(Path.Combine(Root, "source.json")))
      {
        string message = view.DataProgress.Text;
        Check(name switch
        {
          "missing" => failed is FileNotFoundException && message.Contains(@"images\originals") &&
            message.Contains("数据库") && message.Contains("原图"),
          "oversize" => failed?.GetType().Name == "LegacyTextLimitException" &&
            message.Contains(1048576.ToString("N0")) && message.Contains("UTF-16") &&
            message.Contains("未合并") && message.Contains("副本"),
          "badcrc" => failed is InvalidDataException && message.Contains("校验") && message.Contains("原图"),
          _ => false
        }, "distinct recovery message " + name);
        Log.WriteLine("feedback " + name);
      }
      panel.Release();
      panel.Close();
    }
    else
    {
      try { await session.ImportAsync(input); }
      catch (Exception e) { failed = e; }
    }
    Check(failed is InvalidDataException or IOException or NotSupportedException or ArgumentException or FormatException,
      "accepted invalid source or unexpected exception");
    Log.WriteLine("rejected " + name + " " + failed!.GetType().Name);
    Check(!session.Busy && BackupCount(files) == (blocked ? 0 : 1), "failure backup");
    Check(await data.Run(s => s.Count(new ClipQuery()) == 1 && s.Get(1)?.Text == LocalOnly &&
      s.GetSetting("retention_days") == null && s.GetSetting("theme") == null), "atomic rollback");
    if (blocked) Check(File.ReadAllText(files.Backups) == "synthetic file blocks directory", "preserve blocker");
    await data.CloseAsync();
  }

  private static async Task RecoverPrevious()
  {
    Log.WriteLine("scenario rollback");
    string backup = Directory.GetFiles(Path.Combine(Output("merge"), "Backups"), "*.sqlite3").Single();
    var files = new AppFiles(Output("rollback"), true);
    File.Copy(backup, files.Database, false);
    using var data = new StoreQueue(files.Database);
    var prefs = await data.Ready;
    Check(prefs.IsPaused && prefs.Theme == "light" && prefs.Days == 5 && prefs.Shortcut == "Ctrl+Alt+K",
      "recovered settings");
    Check(await data.Run(s => s.Count(new ClipQuery()) == 4 && s.Count(new ClipQuery { Filter = ClipFilter.Image }) == 2 &&
      s.Get(1)?.Text == LocalOnly && s.Get(2)?.Pinned == false &&
      s.Get(4)?.Png?.SequenceEqual(Png(3).Png) == true), "recovered unmerged content");
    await data.CloseAsync();
  }

  private static async Task Exercise()
  {
    var sourceLocks = Directory.GetFiles(Path.GetDirectoryName(Old)!, "*", SearchOption.AllDirectories)
      .Select(File.OpenRead).ToArray();
    try
    {
      await EmptyWithUi();
      foreach (string scenario in new[] { "merge", "implicit", "relocated", "restore", "expired" })
        await Populate(scenario);
      await RecoverPrevious();
      foreach (string scenario in new[] { "missing", "tampered", "invalid", "badcrc", "outside", "blocked", "oversize", "fallback" })
        await Reject(scenario);
    }
    finally
    {
      foreach (var stream in sourceLocks) stream.Dispose();
    }
  }
}
