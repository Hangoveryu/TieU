using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using TieU.Capture;
using TieU.Desktop;
using TieU.Desktop.Services;
using TieU.Desktop.Sync;
using TieU.Desktop.Themes;
using TieU.Storage;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  // This entry point is behind the same private window station gate as all panel tests.
  // The QR bitmap goes through an anonymous pipe to the lab runner and never to disk.
  private static async Task RunCompanion(bool resume)
  {
    Check(Console.IsInputRedirected && Console.IsOutputRedirected, "lab requires anonymous pipes");
    var files = new AppFiles(Folder, true);
    using var data = new StoreQueue(files.Database);
    var options = await data.Ready;
    options.Theme = "light";
    Palette.Apply(options.Theme, options.ThemePreset);
    using var session = new HistorySession(files, data, options, isolatedSync: true);
    var sync = session.Phone;
    MainWindow? panel = null;
    bool keepPairing = false, attemptedFirstPaste = false;
    if (!resume)
    {
      panel = new MainWindow(session);
      await panel.OpenAsync(false, true);
      await Click(panel.Options.SyncTab);
      await Snap(panel, "sync-start");
      long now = LanSync.Now;
      await data.Execute(db =>
      {
        for (int i = 1; i <= 12; i++) db.RecordText("Desktop-" + i + " · 合成记录", "Sample", now - 10000 + i);
        db.RecordText("123456", "Sample", now);
      });
      await sync.InviteAsync("10.0.2.2", true);
      await Until(() => panel.Options.PhoneQr.Source != null, "qr not ready");
      var png = new PngBitmapEncoder();
      png.Frames.Add(BitmapFrame.Create((BitmapSource)panel.Options.PhoneQr.Source));
      using var stream = new MemoryStream();
      png.Save(stream);
      Console.WriteLine(Convert.ToBase64String(stream.ToArray()));
    }
    // This isolated session does not start the app's global hotkeys or its
    // capture worker. Model the notification and durable queue separately so
    // a desktop copy may reach the network after a newer phone copy.
    long desktopFirst = 0, initialCursor = resume ? await data.Run(db => db.SyncCursor) : 0, lastReceipt = 0;
    long initialOutgoing = 0;
    int sent = 0, soakPastes = 0, wakes = 0;
    static long Outgoing(ClipStore store) =>
      long.Parse(store.GetSetting("sync:out")!, System.Globalization.CultureInfo.InvariantCulture);
    uint localSequence = 0;
    long SimulateCopy(string sample)
    {
      if (sample.Length == 0) Clipboard.Clear();
      else Clipboard.SetText(sample);
      long at = LanSync.Now;
      sync.ClipboardChanged(ClipboardWriter.CurrentSequence, at);
      return at;
    }
    int phoneStart = 0;
    string WeekState(bool persisted)
    {
      // Compare fixed-width aggregates locally. The test pipe carries only
      // result labels, never clipboard values, timestamps or a diagnostic file.
      var report = sync.Week.Snapshot();
      if (persisted)
      {
        var (local, remote) = new WeekFile(files).Load();
        report = local == null || remote == null ? local : local.Concat(remote).ToArray();
      }
      if (report == null)
      {
        string path = Path.Combine(files.DataDirectory, "sync-week.json");
        Check(!File.Exists(path) && !File.Exists(path + ".pending"), "unexpected weekly report on disk");
        return "Off";
      }
      const int size = 2 + 7 * 16;
      Check(report.Length == size || report.Length == 2 * size, "unexpected week report size");
      for (int offset = 0; offset < report.Length; offset += size)
      {
        Check(report[offset] > 0 && report[offset + 1] is >= 0 and <= 10080, "invalid week bounds");
        Check(report.Skip(offset + 2).Take(16).All(i => i is >= 0 and <= 1000000000) &&
          report.Skip(offset + 18).Take(6 * 16).All(i => i == 0), "unexpected week counters");
      }
      if (report.Length == size) return "Local";
      if (phoneStart == 0) phoneStart = report[size];
      Check(phoneStart == report[size], "phone week restarted instead of resuming");
      // Day one: phone -> desktop history + primary, phone capture, and
      // desktop -> phone history + primary. Neither direction may echo.
      int[] counts = { report[2 + 4], report[2 + 5], report[size + 2 + 7],
        report[size + 2 + 8], report[size + 2 + 9] };
      Check(counts.All(n => n <= 1) && report[2 + 6] == 0, "duplicate or unexpected replay");
      if (counts.All(n => n == 0)) return "Empty";
      if (!counts.All(n => n == 1)) return "Pending";
      // A pause recorded after the initial counts proves this isn't just
      // the old remote snapshot still present on the desktop.
      return report[size + 2 + 13] == 1 ? "Restored" : "Matched";
    }
    try
    {
      while (await Task.Run(Console.ReadLine) is string command)
      {
        switch (command)
        {
          case "soak-start":
            Check(sync.Online && sent == 0, "continuous test needs connection");
            sync.Configure(true, true);
            (initialCursor, initialOutgoing) = await data.Run(db => (db.SyncCursor, Outgoing(db)));
            break;
          case "soak-send":
            Check(sync.Online && sent == soakPastes && sent < 100, "unexpected desktop copy");
            string numbered = "LabDesk" + (++sent);
            long sampledAt = SimulateCopy(numbered);
            localSequence = ClipboardWriter.CurrentSequence;
            await data.Execute(db => sync.RecordCopy(db, numbered, "Sample", sampledAt, localSequence));
            break;
          case "soak-check":
            Check(sent == soakPastes + 1, "no outstanding sample");
            bool updated = ClipboardWriter.CurrentSequence != localSequence;
            string expectedBody = "LabPhone" + sent;
            string verdict = "Waiting";
            if (updated && await data.Run(db => db.SyncCursor == initialCursor + sent &&
                db.Find(new ClipQuery { Source = "手机" }, 1).Single().Text == expectedBody))
            {
              verdict = PasteIntoEditor() == expectedBody ? "Passed" : "Mismatch";
              if (verdict == "Passed") soakPastes++;
            }
            Console.WriteLine($"{sync.Paired} {sync.Online} {verdict}");
            continue;
          case "soak-end":
            bool complete = sent > 0 && soakPastes == sent && await data.Run(db =>
            {
              var all = db.Find(new ClipQuery { Text = "Lab" }, 1000);
              return db.SyncCursor == initialCursor + sent && Outgoing(db) == initialOutgoing + sent &&
                all.Count == 2 * sent && Enumerable.Range(1, sent).All(i =>
                  all.Any(r => r.Source == "手机" && r.Text == "LabPhone" + i) &&
                  all.Any(r => r.Source == "Sample" && r.Text == "LabDesk" + i));
            });
            Console.WriteLine($"{sync.Paired} {sync.Online} {(complete ? "Passed" : "Mismatch")}");
            continue;
          case "stop-for-logon":
            Check(sync.Online && sync.Paired, "logon test needs established pairing");
            sync.Configure(true, true);
            initialCursor = await data.Run(db => db.SyncCursor);
            sync.Dispose();
            break;
          case "exit-for-logon":
            Check(initialCursor > 0 && sync.Paired && !sync.Online, "not ready to exit for logon");
            keepPairing = true;
            return;
          case "logon":
            // The launcher may have already replaced this entire process.
            // Both modes use a private clipboard in the same Windows session.
            Check(!sync.Online && initialCursor > 0, "missing logon baseline");
            Clipboard.Clear();
            localSequence = ClipboardWriter.CurrentSequence;
            if (!resume) sync = new LanSync(session, () => { }, loopback: true);
            else
            {
              // Observe notifications without delaying the fixed first action.
              var elapsed = System.Diagnostics.Stopwatch.StartNew();
              bool connected = false, receivedFirst = false;
              sync.Updated += () =>
              {
                if (!connected && sync.Online)
                {
                  connected = true;
                  Log.WriteLine($"Online after {elapsed.ElapsedMilliseconds} ms from restore request");
                }
                if (!receivedFirst && sync.Receipt != null)
                {
                  receivedFirst = true;
                  Log.WriteLine($"Receipt after {elapsed.ElapsedMilliseconds} ms from restore request");
                }
              };
            }
            await sync.RestoreAsync(localSequence);
            Check(sync.Paired && sync.Enabled && sync.Replace, "logon pairing not restored");
            break;
          case "logon-filtered":
            bool stored = sync.Online && sync.Receipt != null && await data.Run(db =>
              db.SyncCursor == initialCursor + 1 && db.Find(new ClipQuery { Source = "手机" })
                .Any(item => item.Text == "https://example.invalid/earlier"));
            string skipped = !stored ? "Waiting" : ClipboardWriter.IsStillEmpty(localSequence) &&
              sync.Receipt!.Contains("仅存历史") ? "Passed" : "Mismatch";
            Console.WriteLine($"{sync.Paired} {sync.Online} {skipped}");
            continue;
          case "logon-first": case "logon-first-two": case "logon-first-three":
            // No database, receipt or connection check before this single attempt.
            Check(resume && !attemptedFirstPaste, "first paste must be attempted once");
            attemptedFirstPaste = true;
            bool expectedLink = PasteIntoEditor() == "https://example.invalid/phone" +
              command.Substring("logon-first".Length);
            bool pairDelivered = await data.Run(db => db.SyncCursor == initialCursor + 2);
            string firstPaste = !pairDelivered ? "Pending" : !expectedLink ? "Mismatch" :
              sync.Receipt?.Contains("已接续") == true ? "Passed" : "Receipt";
            Console.WriteLine($"{sync.Paired} {sync.Online} {firstPaste}");
            continue;
          case "logon-after":
            // Only classify a late arrival. Do not paste again after a miss.
            Check(attemptedFirstPaste, "cannot poll before first attempt");
            bool delivered = await data.Run(db => db.SyncCursor == initialCursor + 2);
            string late = !delivered || sync.Receipt == null ? "Waiting" :
              sync.Receipt.Contains("已接续") ? "Updated" : "History";
            Console.WriteLine($"{sync.Paired} {sync.Online} {late}");
            continue;
          case "logon-paste":
            bool ready = sync.Online && sync.Receipt != null &&
              await data.Run(db => db.SyncCursor == initialCursor + 2);
            string outcome = !ready ? "Waiting" : sync.Receipt!.Contains("已接续") &&
              PasteIntoEditor() == "https://example.invalid/phone" ? "Passed" : "Mismatch";
            Console.WriteLine($"{sync.Paired} {sync.Online} {outcome}");
            continue;
          case "pause": sync.Configure(false, false); break;
          case "resume": sync.Configure(true, false); break;
          case "live": sync.Configure(true, true); break;
          case "week-start": case "week-state": case "week-file": case "week-clear":
            if (command == "week-start") Check(sync.Week.Start(), "failed to start desktop week");
            if (command == "week-clear") Check(sync.Week.Clear(), "failed to clear desktop week");
            Console.WriteLine($"{sync.Paired} {sync.Online} {WeekState(command == "week-file")}");
            continue;
          case "drop-short": case "drop-long": case "drop-pause":
            Check(sync.Online && sync.Replace, "reconnect test needs an active auto-update session");
            initialCursor = await data.Run(db => db.SyncCursor);
            lastReceipt = sync.Last;
            SimulateCopy("Desktop-baseline");
            localSequence = ClipboardWriter.CurrentSequence;
            if (command == "drop-pause") sync.Configure(false, false);
            else sync.DropLinkForTest(TimeSpan.FromSeconds(command == "drop-long" ? 36 : 12));
            break;
          case "wake-desktop":
            // Exercise just the application's Windows lock callbacks. Never
            // lock the workstation or change its power or network settings.
            session.Suspend(true, false);
            Check(sync.Blocked && !sync.Online, "Windows lock must close the test listener");
            session.Suspend(false, false);
            sync.DropLinkForTest(TimeSpan.FromSeconds(5));
            break;
          case "local-during-gap":
            Check(!sync.Online, "desktop change must occur while disconnected");
            SimulateCopy("Desktop-newer");
            localSequence = ClipboardWriter.CurrentSequence;
            break;
          case "gap-single": case "gap-burst": case "gap-newer": case "gap-expired": case "gap-paused":
            var samples = command switch
            {
              "gap-single" => new[] { "Phone-gap-single" },
              "gap-burst" => new[] { "Phone-gap-first", "Phone-gap-last" },
              "gap-newer" => new[] { "Phone-gap-earlier" },
              "gap-expired" => new[] { "Phone-gap-expired" },
              _ => new[] { "Phone-gap-paused" }
            };
            // Wait for history AND the end of the exchange. Reading the old
            // primary clip before the writer has run would be a false pass.
            bool committed = sync.Online && sync.Last > lastReceipt && await data.Run(db =>
            {
              var rows = db.Find(new ClipQuery { Source = "手机" }).Select(row => row.Text).ToArray();
              return db.SyncCursor == initialCursor + samples.Length && samples.All(sample => rows.Contains(sample));
            });
            string result = "Waiting";
            if (committed)
            {
              bool update = command is "gap-burst" or "gap-single";
              string expected = update ? samples.Last() : command == "gap-newer" ? "Desktop-newer" : "Desktop-baseline";
              bool changed = ClipboardWriter.CurrentSequence != localSequence;
              bool resumed = sync.Receipt?.Contains("重连后已更新") == true;
              result = changed == update && resumed == update && PasteIntoEditor() == expected ? "Passed" : "Mismatch";
            }
            Console.WriteLine($"{sync.Paired} {sync.Online} {result}");
            continue;
          case "browser":
            if (!sync.Replace) sync.Configure(true, true);
            SetBrowserText();
            sync.ClipboardChanged(ClipboardWriter.CurrentSequence, LanSync.Now);
            break;
          case "editor":
            var pasted = PasteIntoEditor() switch
            {
              "SMS OTP 123456 valid now" => "Full",
              "017294" => "Digits",
              "Code-check" => "Ordinary",
              "Phone-auto" => "Auto",
              "Phone-cleared" => "Cleared",
              _ => "Waiting"
            };
            Console.WriteLine($"{sync.Paired} {sync.Online} {pasted}");
            continue;
          case "latest-start":
            sync.Configure(true, true);
            initialCursor = await data.Run(db => db.SyncCursor);
            break;
          case "burst": case "pages": case "full":
            int count = command switch { "burst" => 3, "full" => 8, _ => 11 };
            string last = "Desktop-" + command;
            long stamp = SimulateCopy(last);
            uint sequence = ClipboardWriter.CurrentSequence;
            await data.Execute(db =>
            {
              // No network read can split the enqueue operation itself.
              for (int i = 1; i < count; i++)
                db.RecordSyncedText(last + "-" + i, "Sample", stamp - count + i);
              sync.RecordCopy(db, last, "Sample", stamp, sequence);
            });
            break;
          case "empty":
            SimulateCopy("");
            Check(!Clipboard.ContainsText(), "synthetic clipboard must start empty");
            break;
          case "desktop-first":
            desktopFirst = SimulateCopy("Desktop-first");
            break;
          case "publish-first":
            Check(desktopFirst > 0, "no staged desktop event");
            await data.Execute(db => db.RecordSyncedText("Desktop-first", "Sample", desktopFirst));
            desktopFirst = 0;
            break;
          case "desktop-last": case "desktop-expired": case "desktop-earlier": case "desktop-paused":
          case "desktop-awake": case "wake-sample":
            string desktopSample = command == "wake-sample" ? "Desktop-wake-" + (++wakes) :
              "Desktop-" + command.Substring("desktop-".Length);
            long desktopLast = SimulateCopy(desktopSample);
            uint sampleSequence = ClipboardWriter.CurrentSequence;
            await data.Execute(db => sync.RecordCopy(db, desktopSample, "Sample", desktopLast, sampleSequence));
            break;
          case "latest-check":
            // Return labels only. The input cursor also detects an echo when
            // history deduplication would hide it.
            var current = Clipboard.GetText() switch
            {
              "Phone-empty" => "Empty",
              "Phone-last" => "Phone",
              "Desktop-last" => "Desktop",
              _ => "Waiting"
            };
            var progress = await data.Run(db =>
            {
              var text = db.Find(new ClipQuery { Source = "手机" }).Select(row => row.Text).ToArray();
              long expected = initialCursor + (current == "Empty" ? 1 : current == "Phone" ? 2 : 3);
              return db.SyncCursor == expected && text.Contains("Phone-empty")
                && (current == "Empty" || text.Contains("Phone-last"))
                && (current != "Desktop" || text.Contains("Phone-first"));
            });
            Console.WriteLine($"{sync.Paired} {sync.Online} {(progress ? current : "Waiting")}");
            continue;
          case "push": case "offline": case "fresh": case "cleared":
            await data.Execute(db => db.RecordSyncedText("Desktop-" + command, "Sample", LanSync.Now));
            break;
          case "forget": await sync.ForgetAsync(); break;
          case "stats": break;
          case "codes":
            // Full-string comparisons stay inside this synthetic desktop. Never return
            // clipboard data, including a truncated or unexpectedly accepted sample.
            var markers = await data.Run(db => string.Join(",", db.Find(new ClipQuery { Source = "手机" })
              .Select(r => r.Text).Where(t => t?.StartsWith("Phone-", StringComparison.Ordinal) != true)
              .Select(t => t switch
              {
                "SMS OTP 123456 valid now" => "Full",
                "017294" => "Digits",
                "Code-check" => "Barrier",
                _ => "Unexpected"
              }).OrderBy(t => t, StringComparer.Ordinal)));
            Console.WriteLine($"{sync.Paired} {sync.Online} {markers}");
            continue;
          case "screens":
            if (panel == null) throw new InvalidOperationException("no panel on quiet launch");
            Check(sync.Paired && panel.Options.PhoneQr.Source == null, "invitation should be hidden");
            await Snap(panel, "sync-online");
            options.Theme = "dark";
            Palette.Apply(options.Theme, options.ThemePreset);
            panel.RefreshTheme();
            panel.Width = panel.MinWidth;
            panel.Height = panel.MinHeight;
            await Snap(panel, "sync-compact", 1.5);
            break;
          case "end": return;
          default: throw new InvalidOperationException();
        }
        string received = await data.Run(db => string.Join(",", db.Find(new ClipQuery { Source = "手机" }, 500)
          .Select(r => r.Text).Where(t => t is "Phone-before" or "Phone-now" or "Phone-later" or
            "Phone-auto" or "Phone-recovered" or "Phone-paused" or "Phone-resumed" or "Phone-manual" or
            "Phone-unlocked" or "Phone-cleared" or "Phone-newer")
          .OrderBy(t => t, StringComparer.Ordinal)));
        Console.WriteLine($"{sync.Paired} {sync.Online} {received}");
      }
    }
    finally
    {
      if (!keepPairing) await sync.ForgetAsync();
      if (sync != session.Phone) sync.Dispose();
      panel?.Release();
      panel?.Close();
    }
  }
}
