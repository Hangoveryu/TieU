using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading.Tasks;
using System.Windows;
using TieU.Capture;
using TieU.Desktop.Services;
using TieU.Desktop.Sync;
using TieU.Storage;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  // Simulate separate launches against one disposable pairing. No registry
  // entries, session switches, global shortcuts or interactive desktop access.
  private static async Task CheckStartupHandoff()
  {
    var files = new AppFiles(Path.Combine(Folder, "startup"), true);
    var key = new byte[32];
    using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(key);
    var (pin, cursor) = await CheckStartupBoundaries(files, key);
    await CheckStartupRestarts(files, pin, key, cursor);
    Log.WriteLine("PASS paired autostart, native paste, exact-page drain, replay, local changes and privacy");
  }

  private static async Task ProbeStartup(LabPhone peer, bool? expected)
  {
    Check(peer.Accepted && (await peer.Exchange(long.MaxValue)).Cursor == long.MaxValue &&
      (await peer.Exchange(long.MaxValue - 1)).Cursor == long.MaxValue &&
      (await peer.Exchange(long.MaxValue - 2)).Cursor == long.MaxValue, "paired mobile capabilities");
    if (!expected.HasValue) return; // Previous phone version.
    var response = await peer.Exchange(long.MaxValue - 3);
    Check(response.Cursor == (expected.Value ? long.MaxValue : 0) && response.Items.Length == 0,
      expected.Value ? "eligible autostart" : "no startup grant outside automatic restore");
  }

  private static async Task<(byte[] Pin, long Cursor)> CheckStartupBoundaries(AppFiles files, byte[] key)
  {
    using var data = new StoreQueue(files.Database);
    var preferences = await data.Ready;
    HistorySession Launch() => new(files, data, preferences, isolatedSync: true);
    static byte[] Decode(string part) =>
      Convert.FromBase64String(part.Replace('-', '+').Replace('_', '/') + "=");
    byte[] pin;

    uint pristine = ClipboardWriter.CurrentSequence;
    Log.WriteLine($"First logon simulation starts with pristine sequence {pristine}");
    using (var first = Launch())
    {
      await first.Phone.InviteAsync("10.0.2.2", false);
      var parts = first.Phone.Code!.Split('/');
      pin = Decode(parts[6]);
      using var peer = await LabPhone.ConnectAsync(pin, Decode(parts[7]), key);
      first.Phone.Configure(true, true);
      await ProbeStartup(peer, false);
      await peer.Exchange(0);
    }

    async Task Restore(bool? grant, Func<LabPhone, Task>? use = null, bool automatic = true,
      string? existing = null, Action<LanSync>? beforeConnect = null)
    {
      if (existing != null) Clipboard.SetText(existing);
      else if (ClipboardWriter.CurrentSequence != pristine) Clipboard.Clear();
      uint initial = ClipboardWriter.CurrentSequence;
      using var session = Launch();
      var sync = session.Phone;
      await sync.RestoreAsync(automatic ? initial : null);
      Check(sync.Enabled && sync.Replace, "original pairing and preferences restored");
      beforeConnect?.Invoke(sync);
      long prior = await data.Run(s => s.SyncCursor);
      using var peer = await LabPhone.ConnectAsync(pin, null, key);
      await ProbeStartup(peer, grant);
      Check(await data.Run(s => s.SyncCursor) == prior, "startup probes never advance the cursor");
      if (use != null) await use(peer);
      if (existing != null) Check(PasteIntoEditor() == existing, "preserve clipboard from before launch");
    }

    const string link = "https://example.invalid/bring-to-desktop";
    long copied = LanSync.Now - 26L * 3600000;
    SyncText Startup(long id, string text) => new(id, copied, text, false, startup: true);
    SyncText[] Full(long first, string text) => Enumerable.Range(0, 7)
      .Select(i => new SyncText(first + i, copied - 100 + i, "history " + (first + i), true))
      .Append(Startup(first + 7, text)).ToArray();

    await Restore(true, async peer =>
    {
      uint initial = ClipboardWriter.CurrentSequence;
      Check(initial == pristine, "untouched clipboard at first logon");
      var page = await peer.Exchange(0, Full(1, link));
      Check(page.Cursor == 8 && ClipboardWriter.CurrentSequence == initial, "no intermediate startup write");
      await peer.Exchange(0);
      Check(PasteIntoEditor() == link && await data.Run(db =>
        db.Find(new ClipQuery { Source = "手机" }).Any(r => r.Text == link && r.CreatedAt == copied)),
        "first native paste and original phone time after overnight startup");
      uint written = ClipboardWriter.CurrentSequence;
      await peer.Exchange(0, new SyncText(8, copied, link, true));
      Check(ClipboardWriter.CurrentSequence == written, "replay cannot repeat the startup write");
    });
    await Restore(false, automatic: false);
    await Restore(false, existing: "already copied on desktop");
    await Restore(false, beforeConnect: s => { s.Configure(false, true); s.Configure(true, true); });
    await Restore(false, beforeConnect: s => { s.Configure(true, false); s.Configure(true, true); });
    await Restore(false, beforeConnect: _ => { Clipboard.SetText("local change"); Clipboard.Clear(); });
    await Restore(true, async peer =>
    {
      uint initial = ClipboardWriter.CurrentSequence;
      await peer.Exchange(0, Startup(8, link));
      Check(ClipboardWriter.CurrentSequence == initial, "lost acknowledgement cannot resurrect the clipboard");
    });
    await Restore(true, async peer =>
    {
      uint initial = ClipboardWriter.CurrentSequence;
      await peer.Exchange(0, Full(9, "superseded proposal"));
      await peer.Exchange(0, new SyncText(17, copied + 1, "later queued history", true));
      await peer.Exchange(0);
      Check(ClipboardWriter.CurrentSequence == initial, "another page invalidates the old startup proposal");
    });
    await Restore(true, async peer =>
    {
      await peer.Exchange(0, Full(18, "no overwrite during drain"));
      Clipboard.SetText("new desktop copy");
      await peer.Exchange(0);
      Check(PasteIntoEditor() == "new desktop copy", "desktop copy wins during startup drain");
    });
    await Restore(true, async peer =>
    {
      Clipboard.SetText("temporary local copy");
      Clipboard.Clear();
      uint cleared = ClipboardWriter.CurrentSequence;
      await peer.Exchange(0, Startup(26, "stale after clear"));
      Check(ClipboardWriter.CurrentSequence == cleared, "an empty clipboard can still have changed");
    });
    await Restore(true, async peer =>
    {
      uint initial = ClipboardWriter.CurrentSequence;
      await peer.Exchange(0, new SyncText(27, copied, "explicit history", true),
        new SyncText(28, copied, "000012", true, true), Startup(29, "验证码 000013"));
      Check(ClipboardWriter.CurrentSequence == initial && await data.Run(db =>
        db.SyncCursor == 29 && db.Find(new ClipQuery { Source = "手机" }).All(r => r.Text != "验证码 000013")),
        "history and verification codes cannot take startup permission");
    });
    await Restore(null, async peer =>
    {
      uint initial = ClipboardWriter.CurrentSequence;
      await peer.Exchange(0, new SyncText(30, copied, "legacy queued copy", true));
      Check(ClipboardWriter.CurrentSequence == initial, "old peer continues history-only startup");
    });

    await Restore(true, async peer =>
    {
      uint initial = ClipboardWriter.CurrentSequence;
      await peer.Exchange(0, Full(31, "remove before final page"));
      await data.Execute(db => db.Delete(new[] { db.Find(new ClipQuery { Source = "手机" })
        .Single(i => i.Text == "remove before final page").Id }));
      await peer.Exchange(0);
      Check(ClipboardWriter.CurrentSequence == initial, "delete during page drain invalidates the proposal");
    });
    await Restore(true, async peer =>
    {
      const string aged = "https://example.invalid/later";
      long at = LanSync.Now - (preferences.Days + 1L) * 86400000L;
      await peer.Exchange(0, new SyncText(39, at, aged, false, startup: true));
      Check(PasteIntoEditor() == aged && await data.Run(db => db.SyncCursor == 39 &&
        db.Find(new ClipQuery { Source = "手机" }).All(r => r.Text != aged)),
        "last copy does not expire or restore history outside retention");
    });
    using (var last = Launch())
    {
      Clipboard.Clear();
      await last.Phone.RestoreAsync(ClipboardWriter.CurrentSequence);
      using (var peer = await LabPhone.ConnectAsync(pin, null, key))
      {
        await ProbeStartup(peer, true);
        await peer.Exchange(0);
      }
      await Until(() => !last.Phone.Online, "autostart exchange ended");
      using var retry = await LabPhone.ConnectAsync(pin, null, key);
      await ProbeStartup(retry, false);
      uint initial = ClipboardWriter.CurrentSequence;
      await retry.Exchange(0, new SyncText(40, LanSync.Now - 31000, "ordinary reconnect", false, reconnect: true));
      Check(ClipboardWriter.CurrentSequence == initial, "normal recovery still limited to thirty seconds");
    }
    return (pin, await data.Run(db => db.SyncCursor));
  }

  // Close the actual store, listener and TLS client between launches. The
  // disposable window station stays alive; this does not reboot Windows.
  private static async Task CheckStartupRestarts(AppFiles files, byte[] pin, byte[] key, long acknowledged)
  {
    const int rounds = 10;
    const string prefix = "https://example.invalid/restart/";
    var query = new ClipQuery { Source = "手机", Text = prefix };
    for (int round = 1; round <= rounds; round++)
    {
      string label = $"startup recovery {round}";
      string url = prefix + round + "/offline";
      var offer = new SyncText(acknowledged + 1, LanSync.Now - 86400000, url, false, startup: true);
      Clipboard.Clear();
      using (var data = new StoreQueue(files.Database))
      using (var session = new HistorySession(files, data, await data.Ready, isolatedSync: true))
      {
        await session.Phone.RestoreAsync(ClipboardWriter.CurrentSequence);
        Check(await data.Run(db => db.SyncCursor == acknowledged && db.Count(query) == 2 * (round - 1)),
          label + " previous progress survived reopening");
        using var peer = await LabPhone.ConnectAsync(pin, null, key);
        await ProbeStartup(peer, true);
        // Model a phone stopping before it persists the response. Discard
        // the entire reply and resend the exact pending row on next logon.
        _ = await peer.Exchange(0, offer);
        Check(PasteIntoEditor() == url && await data.Run(db => db.SyncCursor == offer.Sequence &&
          db.Find(query).Single(r => r.Text == url).CreatedAt == offer.CreatedAt),
          label + " first native paste and committed phone copy");
      }

      Clipboard.Clear();
      uint empty = ClipboardWriter.CurrentSequence;
      using var reopened = new StoreQueue(files.Database);
      using var restored = new HistorySession(files, reopened, await reopened.Ready, isolatedSync: true);
      var sync = restored.Phone;
      await sync.RestoreAsync(empty);
      using (var retry = await LabPhone.ConnectAsync(pin, null, key))
      {
        await ProbeStartup(retry, true);
        var replay = await retry.Exchange(0, offer);
        Check(replay.Cursor == offer.Sequence && replay.Items.Length == 0 &&
          ClipboardWriter.IsStillEmpty(empty) && await reopened.Run(db =>
            db.SyncCursor == replay.Cursor && db.Count(query) == 2 * round - 1),
          label + " acknowledged replay without duplicate, echo or clipboard write");
        acknowledged = replay.Cursor;
      }

      await Until(() => !sync.Online, label + " peer disconnected");
      string later = prefix + round + "/gap";
      var gap = new SyncText(acknowledged + 1, LanSync.Now, later, false, reconnect: true);
      string local = "new local copy " + round;
      Clipboard.SetText(local);
      uint changed = ClipboardWriter.CurrentSequence;
      using (var peer = await LabPhone.ConnectAsync(pin, null, key))
      {
        await ProbeStartup(peer, false);
        var reply = await peer.Exchange(0, gap);
        Check(reply.Cursor == gap.Sequence && reply.Items.Length == 0 && PasteIntoEditor() == local &&
          ClipboardWriter.CurrentSequence == changed && await reopened.Run(db =>
            db.SyncCursor == reply.Cursor && db.Count(query) == 2 * round &&
            db.Find(query).Single(r => r.Text == later).CreatedAt == gap.CreatedAt &&
            db.ReadSync(0, (_, _) => true).Count == 0),
          label + " gap delivered once, newer local copy preserved, no outgoing echo");
        acknowledged = reply.Cursor;
      }
      if (round == rounds) await sync.ForgetAsync();
    }
    Log.WriteLine($"PASS {rounds} store/listener restart pairs, discarded acknowledgements and protected reconnects");
  }
}
