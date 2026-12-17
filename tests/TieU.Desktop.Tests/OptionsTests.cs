using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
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
    await Click(panel.SettingsButton);
    await Click(settings.PrivacyTab);
    using (var hold = new ManualResetEventSlim())
    {
      var delayed = data.Execute(_ =>
      {
        if (!hold.Wait(5000)) throw new TimeoutException("saving stalled");
      });
      try
      {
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
    Check(saved.ProtectSecrets && !saved.CaptureImages && !saved.RememberSource &&
      saved.IsPaused && saved.Excluded == prefs.Excluded, "all changes persisted");
    await Click(settings.Pause);
    await Until(() => !prefs.IsPaused, "resume after durable write");
    settings.Excluded.Clear();
    await Click(settings.SaveNames);
    await Click(settings.Images);
    await Click(settings.Source);
    await Click(settings.DataTab);
    await Click(settings.Five);
    Check(await data.Run(db => db.GetSetting("retention_days")) == "5", "persist explicit default");
    await Click(panel.Back);
    foreach (string invalid in new[] { "?", "-1", "9223372036854775806", "253402300800000" })
    {
      await data.Execute(db => db.SetSetting("pause_until", invalid));
      Check((await data.Run(Preferences.Read)).PauseUntil == long.MaxValue, "malformed pause failed open");
    }
    await data.Execute(db => db.SetSetting("pause_until", "0"));
    foreach (string flag in new[] { "source", "images", "paste", "protect" })
      await data.Execute(db => db.SetSetting(flag, "damaged"));
    var invalidFlags = await data.Run(Preferences.Read);
    Check(!invalidFlags.RememberSource && !invalidFlags.CaptureImages &&
      !invalidFlags.AutoPaste && invalidFlags.ProtectSecrets, "damaged flags fail closed");
    foreach (string flag in new[] { "source", "images", "paste", "protect" })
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
    Check(prefs.Excluded == "" && prefs.CaptureImages && prefs.RememberSource &&
      !prefs.IsPaused, "normal recording profile");
    Log.WriteLine("PASS settings persistence, rapid toggles, privacy and suspend sequencing");
  }
}
