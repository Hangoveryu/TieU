using System;
using System.Diagnostics;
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
  // Keep the same app, pairing and clipboard for each idle interval.
  // Change only the private peer's request schedule, then test each direction.
  private static async Task RunIdleCheck()
  {
    Check(Listeners().Length == 0, "lab port unavailable");
    var files = new AppFiles(Folder, true);
    using var data = new StoreQueue(files.Database);
    using var session = new HistorySession(files, data, await data.Ready, isolatedSync: true);
    var sync = session.Phone;
    await sync.InviteAsync("10.0.2.2", false);
    var parts = sync.Code!.Split('/');
    byte[] Decode(string value) => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/') + "=");
    var pin = Decode(parts[6]);
    var key = new byte[32];
    using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(key);
    static async Task Negotiate(LabPhone peer)
    {
      Check(peer.Accepted && (await peer.Exchange(long.MaxValue)).Cursor == long.MaxValue &&
        (await peer.Exchange(long.MaxValue - 1)).Cursor == long.MaxValue &&
        (await peer.Exchange(long.MaxValue - 2)).Cursor == long.MaxValue, "current preview probes");
    }
    int Count(WeekEvent item) => sync.Week.Snapshot()![2 + (int)item];
    async Task Silence(int expectedDrops)
    {
      uint before = ClipboardWriter.CurrentSequence;
      var watch = Stopwatch.StartNew();
      while (sync.Online && watch.ElapsedMilliseconds < 35000) await Task.Delay(100);
      long observed = watch.ElapsedMilliseconds;
      if (observed < 35000) await Task.Delay((int)(35000 - observed));
      Check(ClipboardWriter.CurrentSequence == before, "no local copy during silence");
      Check(!sync.Online && Count(WeekEvent.Dropped) == expectedDrops, "one timeout per quiet interval");
      Check(Count(WeekEvent.TransferError) == 0 && Count(WeekEvent.Failed) == 0,
        "no failed exchange or write during empty silence");
      Log.WriteLine($"Silence: unchanged clipboard, observed offline after {observed} ms");
    }
    using var first = await LabPhone.ConnectAsync(pin, Decode(parts[7]), key);
    await Negotiate(first);
    sync.Configure(true, true);
    Check(sync.Week.Start(), "lab diagnostics");
    Clipboard.SetText("local idle sample");
    uint sequence = ClipboardWriter.CurrentSequence;
    sync.ClipboardChanged(sequence, LanSync.Now);
    await first.Exchange(0);
    for (int i = 0; i < 10; i++)
    {
      await Task.Delay(3500);
      Check((await first.Exchange(0)).Items.Length == 0, "control did not transfer content");
    }
    Check(sync.Online && Count(WeekEvent.Dropped) == 0 && ClipboardWriter.CurrentSequence == sequence,
      "control lost a connection or changed the clipboard");
    Log.WriteLine("Control: 35 seconds of periodic empty requests, 0 disconnects");
    await Silence(1);
    // First phone copy is made before the greeting, not after recovery.
    var upload = new SyncText(1, LanSync.Now, "phone before reconnect", false, reconnect: true);
    await Task.Delay(100);
    using var next = await LabPhone.ConnectAsync(pin, null, key);
    await Negotiate(next);
    var resumed = await next.Exchange(0, upload);
    Check(resumed.Cursor == 1 && PasteIntoEditor() == upload.Text && Count(WeekEvent.Resumed) == 1,
      "first paste must contain the phone copy made before reconnect");
    Check(Count(WeekEvent.Reconnected) == 1, "phone resume counted once");
    await Task.Delay(100);
    var live = await next.Exchange(0, new SyncText(2, LanSync.Now, "first after silence", false));
    Check(live.Cursor == 2 && PasteIntoEditor() == "first after silence" && Count(WeekEvent.Written) == 1,
      "first native paste after recovery");
    Log.WriteLine("Native editor: first phone copy before reconnect and first live copy passed");

    await Silence(2);
    const string sample = "desktop before reconnect";
    Clipboard.SetText(sample);
    uint outgoing = ClipboardWriter.CurrentSequence;
    long copied = LanSync.Now;
    sync.ClipboardChanged(outgoing, copied);
    await data.Execute(db => sync.RecordCopy(db, sample, "Editor", copied, outgoing));
    await Task.Delay(100);
    using var last = await LabPhone.ConnectAsync(pin, null, key);
    await Negotiate(last);
    var page = await last.Exchange(0);
    Check(page.Items.Length == 1 && page.Items[0].Text == sample && !page.Items[0].Historical &&
      page.Items[0].CreatedAt == copied, "first desktop copy retains eligibility and its original time");
    Check((await last.Exchange(0)).Items[0].Historical, "replay cannot trigger a second write");
    Check(Count(WeekEvent.Reconnected) == 2, "two independent resumptions");
    Log.WriteLine("Desktop to mock: one eligible record, replay history only");
  }
}
