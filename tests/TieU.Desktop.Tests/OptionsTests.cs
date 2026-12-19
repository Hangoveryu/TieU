using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Win32;
using Microsoft.Data.Sqlite;
using TieU.Desktop.Services;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  private static async Task OptionsTests(MainWindow panel, HistorySession session)
  {
    var settings = panel.Options;
    var autostart = new AutoStart(false);
    string command = "\"" + System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "TieU.exe") + "\" --autostart";
    Check(autostart.Owns(command, RegistryValueKind.String), "only our quoted REG_SZ");
    Check(!autostart.Owns(command, RegistryValueKind.ExpandString) &&
      !autostart.Owns(command.ToUpperInvariant(), RegistryValueKind.String) &&
      !autostart.Owns(command + " ", RegistryValueKind.String) &&
      !autostart.Owns(command.TrimStart('"'), RegistryValueKind.String), "preserve unrelated Run entries");
    var data = session.Data;
    var prefs = session.Preferences;
    await data.Execute(db => { db.SetSetting("shortcut", "Ctrl+Alt+K"); db.SetSetting("use_win_v", "yes"); });
    var custom = await data.Run(Preferences.Read);
    Check(custom.Shortcut == "Ctrl+Alt+K" && !custom.UseWinV, "preserve custom key and require explicit opt-in");
    await data.Execute(db => { db.SetSetting("shortcut", "Alt+C"); db.SetSetting("use_win_v", "0"); });
    await Click(panel.SettingsButton);
    Check(custom.WindowPaste && prefs.WindowPaste && settings.WindowPaste.IsChecked == true &&
      settings.WindowPaste.IsEnabled, "window compatibility enabled by default");
    await Click(settings.WindowPaste);
    Check(!prefs.WindowPaste && !(await data.Run(Preferences.Read)).WindowPaste,
      "disable window compatibility independently");
    await Click(settings.AutoPaste);
    Check(!prefs.AutoPaste && !settings.WindowPaste.IsEnabled, "disable window switch when copy only");
    await Click(settings.AutoPaste);
    Check(prefs.AutoPaste && settings.WindowPaste.IsEnabled && settings.WindowPaste.IsChecked == false,
      "restore strict choice when switching back");
    await Click(settings.WindowPaste);
    Check(prefs.WindowPaste && (await data.Run(Preferences.Read)).WindowPaste,
      "persist enabled window compatibility");
    await Click(settings.PrivacyTab);
    var imageFiles = settings.ImageFiles;
    Check(custom.CaptureImageFiles && prefs.CapturePolicy.CaptureImageFiles &&
      imageFiles is { IsVisible: true, IsEnabled: true, IsChecked: true },
      "image file capture available by default on an existing profile");
    double width = panel.Width, height = panel.Height;
    panel.Width = panel.MinWidth;
    panel.Height = panel.MinHeight;
    panel.UpdateLayout();
    var fileOptions = settings.FileOptions;
    fileOptions.BringIntoView();
    await Snap(panel, "privacy-compact");
    var position = fileOptions.TranslatePoint(new Point(), settings.Scroller);
    Check(position.X >= -1 && position.X + fileOptions.ActualWidth <= settings.Scroller.ViewportWidth + 1 &&
      position.Y >= -1 && position.Y + fileOptions.ActualHeight <= settings.Scroller.ViewportHeight + 1,
      "image file switch and hint fit the smallest privacy viewport");
    panel.Width = width;
    panel.Height = height;
    settings.Scroller.ScrollToTop();
    await Click(settings.Images);
    Check(!imageFiles.IsEnabled && imageFiles.IsChecked == true && prefs.CaptureImageFiles &&
      !prefs.CapturePolicy.CaptureImageFiles, "master off disables but retains file choice");
    await Click(settings.Images);
    Check(imageFiles.IsEnabled && imageFiles.IsChecked == true && prefs.CapturePolicy.CaptureImageFiles,
      "master on restores previous file choice");
    using (var hold = new ManualResetEventSlim())
    {
      var delayed = data.Execute(_ =>
      {
        if (!hold.Wait(5000)) throw new TimeoutException("saving stalled");
      });
      try
      {
        await Click(imageFiles);
        Check(prefs.CapturePolicy.CaptureImages && !prefs.CapturePolicy.CaptureImageFiles,
          "file opt-out applies immediately and keeps normal image capture");
        await Click(settings.Images);
        await Click(settings.Source);
        Check(!prefs.CaptureImages && !prefs.RememberSource, "immediate capture switches");
        await Click(settings.Protection);
        await Click(settings.Protection);
        Check(prefs.ProtectSecrets, "last privacy switch wins");
        settings.Excluded.Text = "notepad.exe, code";
        await Click(settings.SaveNames);
        Check(prefs.Excluded == settings.Excluded.Text, "exclusion applied before disk returned");
        await Click(settings.Pause);
        Check(prefs.IsPaused, "pause immediately with blocked queue");
      }
      finally { hold.Set(); }
      await delayed;
    }
    var saved = await data.Run(Preferences.Read);
    Check(!saved.CaptureImageFiles, "persist separate file opt-out");
    Check(saved.ProtectSecrets && !saved.CaptureImages && !saved.RememberSource &&
      saved.IsPaused && saved.Excluded == prefs.Excluded, "all changes persisted");
    await Click(settings.Pause);
    await Until(() => !prefs.IsPaused, "resume after durable write");
    settings.Excluded.Clear();
    await Click(settings.SaveNames);
    await Click(settings.Images);
    Check(imageFiles.IsEnabled && imageFiles.IsChecked == false, "master on respects prior file opt-out");
    await Click(imageFiles);
    Check((await data.Run(Preferences.Read)).CapturePolicy.CaptureImageFiles, "persist renewed file consent");
    await Click(settings.Source);
    await Click(settings.DataTab);
    await Click(settings.Five);
    await Until(() => settings.RetentionOptions.IsEnabled, "initial retention saved");
    Check(await data.Run(db => db.GetSetting("retention_days")) == "5", "persist explicit default");
    foreach (var (option, days) in new[] { (settings.Seven, 7), (settings.Fifteen, 15), (settings.Thirty, 30) })
    {
      await Click(option);
      await Until(() => settings.RetentionOptions.IsEnabled, "retention update finished");
      Check(prefs.Days == days && (await data.Run(Preferences.Read)).Days == days &&
        option.IsChecked == true && settings.DowngradeHint.IsVisible, "persist extended retention " + days);
    }
    panel.Width = panel.MinWidth;
    panel.Height = panel.MinHeight;
    await Snap(panel, "retention-compact");
    Check(settings.Thirty.ActualWidth > 60 && settings.Thirty.ActualHeight >= 30 &&
      settings.DowngradeHint.TranslatePoint(new Point(0, settings.DowngradeHint.ActualHeight), settings.Scroller).Y
      <= settings.Scroller.ViewportHeight + 1, "all day options and downgrade hint fit the compact viewport");
    panel.Width = width;
    panel.Height = height;
    long stamp = DateTimeOffset.UtcNow.AddDays(-10).ToUnixTimeMilliseconds();
    var sample = await data.Run(db =>
    {
      long old = db.RecordText("保留期限测试·普通", "fixture", stamp).Id;
      long pinned = db.RecordText("保留期限测试·置顶", "fixture", stamp).Id;
      db.TogglePin(pinned);
      return (old, pinned);
    });
    await session.CleanAsync();
    bool prompted = false;
    settings.Five.IsChecked = true;
    await settings.ChangeRetentionAsync("5", (caption, message) =>
    {
      prompted = caption == "缩短保留时间" && message.Contains("120 小时");
      return false;
    });
    Check(prompted && settings.Thirty.IsChecked == true && prefs.Days == 30 &&
      await data.Run(db => Preferences.Read(db).Days == 30 && db.Get(sample.old) != null),
      "cancel shorter retention restores radio and keeps data");
    await settings.ChangeRetentionAsync("5", (_, _) => true);
    Check(settings.Five.IsChecked == true && !settings.DowngradeHint.IsVisible && prefs.Days == 5 &&
      await data.Run(db => Preferences.Read(db).Days == 5 && db.Get(sample.old) == null &&
        db.Get(sample.pinned)?.Pinned == true), "shorter retention cleans only expired unpinned records");
    await data.Execute(db => db.Delete(new[] { sample.pinned }));
    await Click(panel.Back);
    foreach (string invalid in new[] { "?", "-1", "00", "01", " 0", "+0", "9223372036854775806", "253402300800000" })
    {
      await data.Execute(db => db.SetSetting("pause_until", invalid));
      Check((await data.Run(Preferences.Read)).PauseUntil == long.MaxValue, "malformed pause failed open");
    }
    await data.Execute(db => db.SetSetting("pause_until", "0"));
    // Simulate old or damaged data without relaxing validation in SetSetting.
    var connection = new SqliteConnectionStringBuilder { DataSource = session.Files.Database, Pooling = false };
    using (var update = new SqliteConnection(connection.ConnectionString))
    {
      update.Open();
      using (var cmd = update.CreateCommand())
      {
        cmd.CommandText = "UPDATE settings SET value=@value WHERE key='theme_preset'";
        cmd.Parameters.AddWithValue("@value", "unknown-preset");
        Check(cmd.ExecuteNonQuery() == 1, "simulate unsupported preset");
        Check((await data.Run(Preferences.Read)) is { Theme: "dark", ThemePreset: "sky" },
          "unsupported preset uses classic appearance without losing dark mode");
      }
      foreach (string invalid in new[] { "01", "03", "1 ", "+1", "-1", "0", "2", "07", "015", "30 ", "31" })
      {
        using var cmd = update.CreateCommand();
        cmd.CommandText = "UPDATE settings SET value=@value WHERE key='retention_days'";
        cmd.Parameters.AddWithValue("@value", invalid);
        Check(cmd.ExecuteNonQuery() == 1, "simulate damaged day count");
        Check((await data.Run(Preferences.Read)).Days == 5, "invalid day count cannot shorten retention");
      }
    }
    await data.Execute(db => db.SetSetting("theme_preset", "sky"));
    await data.Execute(db => db.SetSetting("retention_days", "5"));
    string[] flags = { "source", "images", "image_files", "paste", "window_paste", "protect" };
    foreach (string flag in flags)
      await data.Execute(db => db.SetSetting(flag, "damaged"));
    var invalidFlags = await data.Run(Preferences.Read);
    Check(!invalidFlags.RememberSource && !invalidFlags.CaptureImages && !invalidFlags.CaptureImageFiles &&
      !invalidFlags.AutoPaste && !invalidFlags.WindowPaste && invalidFlags.ProtectSecrets, "damaged flags fail closed");
    foreach (string flag in flags)
      await data.Execute(db => db.SetSetting(flag, "1"));
    // Overlapping sleep and lock notifications must not reactivate capture out of order.
    foreach (bool first in new[] { true, false })
    {
      session.Suspend(true, first);
      session.Suspend(true, !first);
      session.Suspend(false, first);
      Check(session.Suspended && session.Busy, "suspended until both events clear");
      session.Suspend(false, !first);
      Check(!session.Suspended && !session.Busy, "resumed after both events");
    }
    long deadline = DateTimeOffset.UtcNow.AddMilliseconds(180).ToUnixTimeMilliseconds();
    await session.PauseAsync(deadline);
    await Until(() => prefs.PauseUntil == 0, "timed resume");
    Check(await data.Run(db => db.GetSetting("pause_until")) == "0", "durable timed resume");
    var pause = session.PauseAsync(long.MaxValue);
    var resume = session.PauseAsync(0);
    var latest = session.PauseAsync(long.MaxValue);
    await Task.WhenAll(pause, resume, latest);
    Check(prefs.IsPaused && (await data.Run(Preferences.Read)).IsPaused, "racing pause requests");
    await session.PauseAsync(0);
    Check(prefs.Excluded == "" && prefs.CaptureImages && prefs.CaptureImageFiles && prefs.RememberSource &&
      !prefs.IsPaused, "normal recording profile");
    Log.WriteLine("PASS settings persistence, rapid toggles, privacy and suspend sequencing");
  }
}
