using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Services;
using TieU.Storage;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  private static async Task PrivacyTests(MainWindow panel, HistorySession session)
  {
    await session.StartAsync();
    var data = session.Data;
    var settings = panel.Options;
    await Click(panel.SettingsButton);
    await Click(settings.DataTab);
    await data.Execute(_ => { });
    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    var query = new ClipQuery { Text = "隔离面板测试内容-" };
    Check(await data.Run(s => s.Count(query)) == 0, "no prior capture");
    void Request(int step) => File.WriteAllText(Path.Combine(Folder, "privacy-" + step), "");
    for (int i = 0; i < 4; ++i)
    {
      Task reopen = Task.CompletedTask;
      using var wait = new ManualResetEventSlim();
      var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      var blocked = data.Execute(_ =>
      {
        started.TrySetResult(true);
        if (!wait.Wait(6000)) throw new TimeoutException("database did not resume");
      });
      try
      {
        await started.Task;
        Check(data.Pending == 0, "storage barrier");
        Request(i);
        await Until(() => data.Pending == 1, "item waiting to persist " + i);
        if (i == 0)
        {
          await Click(settings.BackupButton);
          Check(!settings.BackupButton.IsEnabled && settings.PrivacyTab.IsEnabled,
            "privacy still available during backup");
          panel.Conceal();
          reopen = panel.OpenAsync(true);
          Check(settings.Data.IsVisible && settings.PrivacyTab.IsEnabled && !reopen.IsCompleted,
            "reopen during backup without waiting for the store");
          await Click(settings.PrivacyTab);
          await Click(settings.Source);
          Check(!session.Preferences.RememberSource, "no source even when backup cannot finish");
        }
        else if (i == 1)
        {
          settings.Excluded.Text = "test-fixture";
          await Click(settings.SaveNames);
          Check(session.Preferences.Excluded == "test-fixture", "new exclusion applied");
        }
        else if (i == 2)
        {
          session.Suspend(true, false);
          session.Suspend(false, false);
        }
        else
        {
          await Click(settings.Pause);
          Check(session.Preferences.IsPaused, "pause before old capture reaches disk");
        }
      }
      finally { wait.Set(); }
      await blocked;
      await reopen;
      await Until(() => settings.BackupButton.IsEnabled, "backup finished");
      Check(await data.Run(s => s.Count(query)) == 0, "stale policy never reached disk " + i);
    }
    await session.PauseAsync(0);
    Request(4);
    var timeout = DateTime.UtcNow.AddSeconds(4);
    while (DateTime.UtcNow < timeout && await data.Run(s => s.Count(query)) == 0) await Task.Delay(40);
    var found = await data.Run(s => s.Find(query));
    Check(found.Count == 1 && found[0].Text == query.Text + 4 && found[0].Source == "",
      "fresh real capture after resume uses new policy");
    Check(Directory.GetFiles(session.Files.Backups, "*.sqlite3").Length == 1, "one controlled backup");
    Log.WriteLine("PASS private clipboard, queued privacy changes, backup controls and resume");
    var images = new ClipQuery { Filter = ClipFilter.Image };
    int before = await data.Run(s => s.Count(images));
    Request(5);
    timeout = DateTime.UtcNow.AddSeconds(4);
    while (DateTime.UtcNow < timeout && await data.Run(s => s.Count(images)) == before) await Task.Delay(40);
    var photos = await data.Run(s => s.Find(images));
    Check(photos.Count == before + 1, "one new image saved despite accompanying file list");
    var photo = photos.Single(item => item.Width == 64 && item.Height == 64);
    var original = await data.Run(s => s.Get(photo.Id));
    Check(original is { Source: "", Text: null, Png: not null } &&
      original.Png.SequenceEqual(File.ReadAllBytes(@"assets\tieu-2\icon-64.png")), "image bytes, no path or source");
    await Click(panel.Back);
    await panel.ReloadAsync();
    var row = panel.History.Items.Cast<ClipRow>().Single(r => r.Item?.Id == photo.Id);
    await Until(() => row.Thumbnail?.PixelWidth == 64, "newly captured thumbnail visible");
    panel.History.SelectedIndex = row.Index;
    await Click(panel.PreviewButton);
    await Until(() => panel.Preview.Picture.Source is BitmapSource { PixelWidth: 64, PixelHeight: 64 },
      "newly captured image opens in preview");
    await Click(panel.Back);
    await Click(panel.SettingsButton);
    await Click(settings.PrivacyTab);
    Log.WriteLine("PASS combined image and file list, SQLite original, WPF thumbnail and preview");
    int refreshed = 0;
    session.OptionsChanged += () => refreshed++;
    typeof(HistorySession).GetMethod("CaptureFailed", BindingFlags.Instance | BindingFlags.NonPublic)!
      .Invoke(session, new object[] { CaptureIssue.ListenerFailed });
    await Until(() => refreshed > 0 && session.ListenerError != null, "listener fault refresh");
    Check(settings.Recording.Text == session.ListenerError, "privacy reflects service fault");
    await Click(panel.Back);
    Check(panel.Banner.IsVisible && panel.BannerText.Text == session.ListenerError, "visible outage banner");
    CheckProfileFiles();
  }

  [DllImport("kernel32", CharSet = CharSet.Unicode)]
  private static extern bool CreateHardLink(string link, string existing, IntPtr reserved);

  private static void CheckProfileFiles()
  {
    var files = new AppFiles(Path.Combine(Folder, "file-guards"), true);
    using (var lease = files.TryAcquireProfile())
      Check(lease != null && files.TryAcquireProfile() == null, "one holder per data directory");
    using (var acquired = files.TryAcquireProfile()) Check(acquired != null, "unowned lock file is reusable");
    var marker = Path.Combine(files.DataDirectory, "history.lock");
    File.WriteAllText(marker, "keep");
    bool blocked = false;
    try { using var lease = files.TryAcquireProfile(); }
    catch (InvalidDataException) { blocked = true; }
    Check(blocked && File.ReadAllText(marker) == "keep", "refuse unknown lock payload");
    var log = Path.Combine(files.DataDirectory, "status.log");
    files.Log("sample.start", new Exception("never print the private message"));
    files.Log("sample.end");
    var lines = File.ReadAllLines(log);
    Check(lines.Length == 2 && lines[0].Contains("sample.start") && !lines[0].Contains("private") &&
      lines[1].Contains("sample.end"), "append only bounded diagnostic metadata");
    var alias = Path.Combine(files.DataDirectory, "alias.txt");
    if (CreateHardLink(alias, log, IntPtr.Zero))
    {
      files.Log("must.skip.link");
      Check(File.ReadAllLines(alias).Length == 2, "refuse linked log");
    }
    else Log.WriteLine("SKIP log hard-link check unavailable");
  }
}
