using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using TieU.Capture;
using TieU.Desktop.Services;
using TieU.Desktop.Sync;
using TieU.Storage;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  private static IPEndPoint[] Listeners() => IPGlobalProperties.GetIPGlobalProperties()
    .GetActiveTcpListeners().Where(end => end.Port == SyncIdentity.Port &&
      (end.Address.Equals(IPAddress.Loopback) || end.Address.Equals(IPAddress.Any)
        || end.Address.Equals(IPAddress.IPv6Any))).ToArray();

  // Program.Main admits this test only inside a disposable TieULab window station.
  // No global hotkey or external network interface. The monitor sees lab data only.
  private static async Task RunLanChecks()
  {
    static byte[] Decode(string part) =>
      Convert.FromBase64String(part.Replace('-', '+').Replace('_', '/') + "=");

    Check(Listeners().Length == 0, "test loopback port must be unused");
    CheckCodeFlags();
    CheckLiveCopies();
    // Must be first, before even Clipboard.Clear increments a pristine sequence.
    await CheckStartupHandoff();
    var files = new AppFiles(Folder, true);
    CheckWeek(files);
    long start = LanSync.Now - 5000;
    var key = new byte[32];
    using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(key);
    byte[] pin, offer;
    const string initial = "隔离桌面新复制";
    const string content = "  手机合成样本\r\n\t🔶  ";
    Clipboard.SetText(initial);
    uint original = ClipboardWriter.CurrentSequence;

    using (var data = new StoreQueue(files.Database))
    using (var session = new HistorySession(files, data, await data.Ready, isolatedSync: true))
    {
      var sync = session.Phone;
      await sync.RestoreAsync();
      Check(!sync.Paired && !sync.Enabled && !sync.Invalid && Listeners().Length == 0,
        "fresh profile must stay offline");
      session.Preferences.Excluded = "Blocked";
      session.Preferences.ProtectSecrets = false;
      sync.RefreshPolicy();
      await data.Execute(store =>
      {
        for (int i = 0; i < 11; i++) store.RecordText("桌面合成历史" + i, "Editor", start + i);
        store.RecordText("624971", "Editor", start + 20);
        store.RecordText("未知来源的旧文字", "", start + 25);
        store.RecordText("应按来源排除", "Blocked", start + 21);
        store.RecordText("已排除应用", "KeePass", start + 22);
        store.RecordText(new string('测', 5800), "Editor", start + 23);
        store.RecordText(new string('a', 5000) + " 验证码 245173", "Editor", start + 24);
      });
      await sync.InviteAsync("10.0.2.2", true);
      Check(sync.Code != null && Listeners().Single().Address.Equals(IPAddress.Loopback),
        "invitation must use isolated listener");
      var parts = sync.Code!.Split('/');
      Check(parts.Length == 8 && parts[0] == "tieu:" && parts[2] == "pair" && parts[3] == "1"
        && parts[4] == "10.0.2.2" && parts[5] == "39768", "invitation endpoint");
      pin = Decode(parts[6]);
      offer = Decode(parts[7]);
      Check(pin.Length == 32 && offer.Length == 32, "invitation fields");
      bool refused = false;
      try { using var bad = await LabPhone.ConnectAsync(new byte[32], offer, key); }
      catch (AuthenticationException) { refused = true; }
      Check(refused, "peer must reject an unpinned certificate");
      using (var bad = await LabPhone.ConnectAsync(pin, new byte[32], key))
        Check(!bad.Accepted && !sync.Paired && sync.Code != null, "invalid invitation must not pair");
      Check(!await data.Run(store => store.SyncActive), "failed pairing must not queue history");

      using (var peer = await LabPhone.ConnectAsync(pin, offer, key))
      {
        Check(peer.Accepted && sync.Enabled && sync.Online && sync.Code == null && !sync.Replace,
          "valid enrollment must consume the invitation");
        var batch = new[] {
          new SyncText(1, start, content, true),
          new SyncText(2, start, "验证码 379915", true),
          new SyncText(3, start - 40L * 86400000, "过期内容", true),
          new SyncText(4, start + 86400000, "时钟错误", false)
        };
        var first = await peer.Exchange(0, batch);
        Check(first.Cursor == 4 && first.Items.Length == 8, "history page and filtered inbound cursor");
        Check(first.Items.Select((r, i) => r.Text == "桌面合成历史" + i && r.Sequence == i + 1 &&
          r.Historical && r.CreatedAt == start + i).All(x => x), "history order, flags and fidelity");
        var second = await peer.Exchange(8, batch);
        Check(second.Cursor == 4 && second.Items.Length == 3 && second.Items.Last().Sequence == 11,
          "second history page must omit protected items");
        Check(await data.Run(store =>
        {
          var rows = store.Find(new ClipQuery { Source = "手机" });
          return rows.Count == 1 && store.Get(rows[0].Id)?.Text == content;
        }), "replay, secrets and timestamps");
        Check((await peer.Exchange(11)).Items.Length == 0, "received history cannot echo");
        Check(original == ClipboardWriter.CurrentSequence && Clipboard.GetText() == initial,
          "initial history must not change current clipboard");
        sync.Configure(true, true);
        await Task.Delay(30);
        await peer.Exchange(11, new SyncText(5, LanSync.Now, "刚补齐的旧记录", true));
        Check(ClipboardWriter.CurrentSequence == original && sync.Receipt?.Contains("补传") == true,
          "explicit historical frame must never replace");
        await peer.Exchange(11);
        long earlier = LanSync.Now;
        await Task.Delay(30);
        Clipboard.SetText("本机在通信间隔内复制");
        uint race = ClipboardWriter.CurrentSequence;
        sync.ClipboardChanged(race, LanSync.Now);
        await Task.Delay(30);
        await peer.Exchange(11, new SyncText(6, earlier, "并发到达", false));
        Check(ClipboardWriter.CurrentSequence == race && sync.Receipt?.Contains("有变化") == true,
          "a delayed packet cannot beat a later local copy");
        var live = await peer.Exchange(11, new SyncText(7, LanSync.Now, "允许的实时样本", false));
        Check(live.Cursor == 7 && PasteIntoEditor() == "允许的实时样本" && sync.Receipt?.Contains("已更新") == true,
          "a later phone copy wins even without an intervening empty exchange");
        sync.Configure(true, false);
        Check(sync.Receipt == null, "disabling replacement must clear previous success");
        await peer.Exchange(11);
        await Task.Delay(30);
        var delayed = new SyncText(8, LanSync.Now, "开启自动替换前已复制", false);
        sync.Configure(true, true);
        await peer.Exchange(11, delayed);
        Check(Clipboard.GetText() == "允许的实时样本", "no replacement before fresh consent baseline");
      }
      await Until(() => !sync.Online, "peer went offline");
      using (var replay = await LabPhone.ConnectAsync(pin, offer, new byte[32]))
        Check(!replay.Accepted, "old invitation must not bind a second key");
      await data.Execute(store => store.RecordSyncedText("离线的补传", "Editor", LanSync.Now));
    }

    Check(Listeners().Length == 0, "dispose must release the listener");
    using (var data = new StoreQueue(files.Database))
    using (var session = new HistorySession(files, data, await data.Ready, isolatedSync: true))
    {
      var sync = session.Phone;
      var restoring = sync.RestoreAsync();
      CapturedItem? localBrowserItem = null;
      sync.Cancel(); // Leaving the settings tab must not cancel a pending restore.
      await restoring;
      Check(sync.Enabled && sync.Replace && sync.Code == null, "pair and options must survive restart");
      using (var wrong = await LabPhone.ConnectAsync(pin, null, offer))
        Check(!wrong.Accepted, "invitation is not a device credential");
      using (var peer = await LabPhone.ConnectAsync(pin, null, key))
      {
        Check(peer.Accepted, "existing device should resume over pinned TLS");
        var page = await peer.Exchange(11, new SyncText(9, LanSync.Now, "断线期间的复制", false));
        Check(page.Cursor == 9 && page.Items.Length == 1 && page.Items[0].Historical
          && page.Items[0].Text == "离线的补传", "surviving queue and reconnect flag");
        Check(Clipboard.GetText() == "允许的实时样本", "first packet on reconnect cannot replace");
      }
      await Until(() => !sync.Online, "resume ended");
      const string full = "  登录验证码：\r\n127-429  请勿转发。\t";
      using (var peer = await LabPhone.ConnectAsync(pin, null, key))
      {
        var probe = await peer.Exchange(long.MaxValue);
        Check(probe.Cursor == long.MaxValue && probe.Items.Length == 0 &&
          await data.Run(store => store.SyncCursor == 9), "code negotiation must not touch history");
        await Task.Delay(30);
        var first = await peer.Exchange(12, new SyncText(10, start, "002431", false, true));
        Check(first.Cursor == 10 && first.Items.Length == 0 && Clipboard.GetText() == "允许的实时样本",
          "records predating the greeting are never live even after negotiation");
        await peer.Exchange(12);
        await Task.Delay(30);
        var now = LanSync.Now;
        await peer.Exchange(12, new SyncText(11, now, full, true, true));
        Check(Clipboard.GetText() == "允许的实时样本", "historical codes must not replace the clipboard");
        var batch = new[] {
          new SyncText(12, now, "OTP 789021", false),
          new SyncText(13, now, "123444", false),
          new SyncText(14, now, "验证码 231171\n密码：示例", true, true),
          new SyncText(15, now, "验证码 4519 tieu://pair/1/lab", false, true),
          new SyncText(16, now, "普通文字错误标记", false, true),
          new SyncText(17, now, "普通文字仍可传输", false)
        };
        var result = await peer.Exchange(12, batch);
        Check(result.Cursor == 17 && result.Items.Length == 0 && await data.Run(store =>
        {
          var rows = store.Find(new ClipQuery { Source = "手机" });
          var texts = rows.Select(row => store.Get(row.Id)?.Text).ToArray();
          return texts.Length == 9 && texts.Contains("002431") && texts.Contains(full)
            && texts.Contains("普通文字仍可传输");
        }), "both code forms preserve original text, mixed credentials and unflagged codes stay out");
        Check(Clipboard.GetText() == "普通文字仍可传输", "only an accepted live item from the batch may win");
        await peer.Exchange(12);
        await Task.Delay(30);
        Check(sync.Week.Start(), "start private counters before independent browser copy");
        var captured = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var monitor = new ClipboardMonitor(new CapturePolicy(), item =>
        {
          if (item.Text == "浏览器合成文字") localBrowserItem = item;
          captured.TrySetResult(localBrowserItem != null);
          return Task.CompletedTask;
        }, _ => captured.TrySetResult(false));
        monitor.ClipboardChanged += sync.ClipboardChanged;
        await monitor.StartAsync();
        // The production monitor ignores copies owned by its own process.
        // Ask the other process on this private station to supply the formats.
        File.WriteAllBytes(Folder + ".web-request", Array.Empty<byte>());
        await Until(() => captured.Task.IsCompleted, "browser clipboard notification");
        Check(await captured.Task, "desktop monitor must capture browser text");
        await Task.Delay(40);
        await peer.Exchange(12, new SyncText(18, LanSync.Now, "004422", false, true));
        Check(await data.Run(store => store.Find(new ClipQuery { Source = "手机" })
          .Any(row => row.Text == "004422")), "six-digit phone sample must be in desktop history");
        Check(PasteIntoEditor() == "004422" && sync.Receipt?.Contains("已更新") == true &&
          !sync.Receipt.Contains("004422"), "six-digit phone sample must paste over older browser text");
      }
      await Until(() => !sync.Online, "reconnect while sync still owns the code");
      using (var peer = await LabPhone.ConnectAsync(pin, null, key))
      {
        await peer.Exchange(long.MaxValue);
        await Task.Delay(30);
        await peer.Exchange(12, new SyncText(19, LanSync.Now, "新到的普通文字", false));
        Check(Clipboard.GetText() == "新到的普通文字", "a fresh copy can supersede a sync code across reconnects");
        long burst = LanSync.Now;
        await Task.Delay(30);
        var fullPage = Enumerable.Range(0, 8).Select(index =>
          new SyncText(20 + index, burst + index, "连续复制" + index, false)).ToArray();
        await peer.Exchange(12, fullPage);
        Check(Clipboard.GetText() == "新到的普通文字" && sync.Receipt?.Contains("等待最新") == true,
          "a full page must not cause an intermediate write");
        await peer.Exchange(12);
        Check(PasteIntoEditor() == "连续复制7" && sync.Receipt?.Contains("已更新") == true,
          "empty final page delivers only the newest copy");
        // Delay the isolated database worker, not the UI or the network.
        // A slow commit may acknowledge history, but has lost its right to write.
        var backlog = data.Execute(_ => System.Threading.Thread.Sleep(2100));
        var slow = await peer.Exchange(12, new SyncText(28, LanSync.Now, "仅合并到历史", false));
        await backlog;
        Check(slow.Cursor == 28 && Clipboard.GetText() == "连续复制7" && sync.Receipt?.Contains("已取消") == true &&
          await data.Run(store => store.Find(new ClipQuery { Source = "手机" })
            .Any(row => row.Text == "仅合并到历史")), "slow admission saves history without replacing");
        await sync.IncludeHistoryAsync();
        long cursor = 12;
        while (true)
        {
          var history = await peer.Exchange(cursor);
          if (history.Items.Length == 0) break;
          Check(history.Items.All(item => item.Historical && item.Text != full && item.Text != "002431" &&
            item.Text != "004422"), "permissions must not carry into history exports");
          cursor = history.Items.Last().Sequence;
        }
        var interrupted = Enumerable.Range(0, 8).Select(index =>
          new SyncText(29 + index, LanSync.Now + index, "连续复制" + (7 - index), false)).ToArray();
        await peer.Exchange(cursor, interrupted);
        Check(sync.Receipt?.Contains("等待最新") == true, "awaiting end of full page");
      }
      await Until(() => !sync.Online, "code session ended");
      Check(sync.Receipt?.Contains("连接已中断") == true, "interrupted page must not show perpetual progress");
      using (var peer = await LabPhone.ConnectAsync(pin, null, key))
      {
        await peer.Exchange(long.MaxValue);
        await peer.Exchange(12);
        Check(sync.Receipt?.Contains("连接已中断") == true && PasteIntoEditor() == "连续复制7",
          "reconnection cannot complete a discarded candidate");
      }
      await Until(() => !sync.Online, "reconnect session ended");
      // Exercise the production admission path after the scripted peer has
      // finished, without disturbing its fixed sequence numbers.
      await data.Execute(store => sync.Record(store, localBrowserItem!));
      int[] counters = sync.Week.Snapshot()!;
      Check(counters[2 + (int)WeekEvent.Queued] == 1 &&
        counters[2 + (int)WeekEvent.Written] > 0 && counters[2 + (int)WeekEvent.Incoming] > 0 &&
        counters[2 + (int)WeekEvent.Failed] > 0 && counters[2 + (int)WeekEvent.InterruptedPage] == 1,
        "real queue, incoming writes, cancellation and interrupted page counted separately");
      sync.Configure(false, false);
      Check(!sync.Enabled && sync.Paired && Listeners().Length == 0, "pause listener");
      sync.Configure(true, false);
      Check(sync.Enabled && Listeners().Length == 1, "resume listener");
      session.Preferences.PauseUntil = LanSync.Now + 60000;
      sync.RefreshPolicy();
      Check(sync.Blocked && Listeners().Length == 0, "recording pause must also stop sync");
      session.Preferences.PauseUntil = 0;
      sync.RefreshPolicy();
      Check(!sync.Blocked && Listeners().Length == 1, "end privacy pause");
      await sync.ForgetAsync();
      Check(!sync.Paired && !sync.Enabled && !sync.Invalid && Listeners().Length == 0
        && SyncIdentity.Load(files) == null, "revoke listener and credentials");
      Check(await data.Run(store => !store.SyncActive && store.SyncCursor == 0
        && store.Count(new ClipQuery { Source = "手机" }) == 20), "revocation keeps imported history only");
      await sync.RestoreAsync();
      Check(!sync.Enabled && !sync.Paired && Listeners().Length == 0, "no recovery after revocation");
      await CheckReconnectPeer(sync, key);
      await CheckDesktopReconnect(session, data, key);
    }
    await CheckSyncReplacements();
    Log.WriteLine("PASS isolated pinned TLS, history, replay, live update, restart, privacy and revocation");
  }

  private static async Task CheckReconnectPeer(LanSync sync, byte[] key)
  {
    await sync.InviteAsync("10.0.2.2", false);
    var parts = sync.Code!.Split('/');
    byte[] Decode(string field) => Convert.FromBase64String(field.Replace('-', '+').Replace('_', '/') + "=");
    var pin = Decode(parts[6]);

    static async Task Negotiate(LabPhone peer)
    {
      Check(peer.Accepted && (await peer.Exchange(long.MaxValue)).Cursor == long.MaxValue &&
        (await peer.Exchange(long.MaxValue - 1)).Cursor == long.MaxValue, "two distinct capability probes");
    }
    static SyncText Resume(long sequence, long at, string text) =>
      new(sequence, at, text, false, reconnect: true);

    Clipboard.SetText("新配对前的合成文字");
    using (var first = await LabPhone.ConnectAsync(pin, Decode(parts[7]), key))
    {
      await Negotiate(first);
      sync.Configure(true, true);
      await Task.Delay(40);
      await first.Exchange(0, Resume(1, LanSync.Now, "上一会话"));
      Check(PasteIntoEditor() == "新配对前的合成文字" && sync.Receipt?.Contains("会话已改变") == true,
        "a fresh listener never accepts a reconnect update");
    }
    await Until(() => !sync.Online, "first connection closed");
    Clipboard.SetText("断线时较早的电脑复制");
    sync.ClipboardChanged(ClipboardWriter.CurrentSequence, LanSync.Now);
    await Task.Delay(40);
    long gap = LanSync.Now;
    await Task.Delay(40);
    using (var broken = await LabPhone.ConnectAsync(pin, null, key))
      Check((await broken.Exchange(long.MaxValue)).Cursor == long.MaxValue, "interrupted second probe");
    await Until(() => !sync.Online, "partial handshake closed");
    using (var resumed = await LabPhone.ConnectAsync(pin, null, key))
    {
      await Negotiate(resumed);
      var response = await resumed.Exchange(0, new SyncText(2, gap - 1, "主动补传", true),
        Resume(3, gap, "合成的最新复制"));
      Check(response.Cursor == 3 && PasteIntoEditor() == "合成的最新复制" &&
        sync.Receipt?.Contains("重连后已更新") == true, "only the eligible last copy is pasted on reconnect");
    }
    await Until(() => !sync.Online, "short reconnect closed");
    long earlier = LanSync.Now;
    await Task.Delay(40);
    Clipboard.SetText("断线时更新的电脑复制");
    sync.ClipboardChanged(ClipboardWriter.CurrentSequence, LanSync.Now);
    using (var laterDesktop = await LabPhone.ConnectAsync(pin, null, key))
    {
      await Negotiate(laterDesktop);
      var response = await laterDesktop.Exchange(0, Resume(4, earlier, "晚到的手机复制"));
      Check(response.Cursor == 4 && PasteIntoEditor() == "断线时更新的电脑复制" &&
        sync.Receipt?.Contains("电脑剪贴板有变化") == true, "newer desktop copy wins even during disconnect");
      await laterDesktop.Exchange(0, new SyncText(5, LanSync.Now, "手动补发的最新记录", true));
      Check(sync.Receipt?.Contains("历史补传") == true && PasteIntoEditor() == "断线时更新的电脑复制",
        "recent explicit history remains historical");
      await laterDesktop.Exchange(0, new SyncText(6, LanSync.Now + 3000, "异常时钟", false));
      Check(sync.Receipt?.Contains("重新校时") == true, "future clock is separate from historical receipt");
      await Until(() => !sync.Online, "reply then renegotiate time");
    }
    await sync.ForgetAsync();
  }

  private static async Task CheckDesktopReconnect(HistorySession session, StoreQueue data, byte[] key)
  {
    var sync = session.Phone;
    await sync.InviteAsync("10.0.2.2", false);
    var parts = sync.Code!.Split('/');
    byte[] Decode(string field) => Convert.FromBase64String(field.Replace('-', '+').Replace('_', '/') + "=");
    var pin = Decode(parts[6]);
    long cursor = 0;

    async Task<LabPhone> Connect(bool week = true)
    {
      await Until(() => !sync.Online, "previous desktop connection closed");
      var peer = await LabPhone.ConnectAsync(pin, sync.Paired ? null : Decode(parts[7]), key);
      Check(peer.Accepted && (await peer.Exchange(long.MaxValue)).Cursor == long.MaxValue &&
        (await peer.Exchange(long.MaxValue - 1)).Cursor == long.MaxValue &&
        (!week || (await peer.Exchange(long.MaxValue - 2)).Cursor == long.MaxValue), "desktop probes");
      return peer;
    }

    async Task<long> Copy(int count = 1, int age = 0, bool race = false, bool delayed = false)
    {
      await Until(() => !sync.Online, "synthetic desktop copy during a gap");
      await Task.Delay(30);
      string sample = "电脑断线样本" + (cursor + count);
      Clipboard.SetText(sample);
      uint sequence = ClipboardWriter.CurrentSequence;
      long at = LanSync.Now - age;
      sync.ClipboardChanged(sequence, at);
      if (delayed)
      {
        await Task.Delay(650);
        Clipboard.SetText(sample);
        sequence = ClipboardWriter.CurrentSequence;
        sync.ClipboardChanged(sequence, at);
      }
      if (race)
      {
        Clipboard.SetText("同毫秒内的另一次复制");
        sync.ClipboardChanged(ClipboardWriter.CurrentSequence, at);
      }
      await data.Execute(db =>
      {
        for (int i = 1; i < count; i++) db.RecordSyncedText(sample + "-" + i, "Editor", at - count + i);
        sync.RecordCopy(db, sample, "Editor", at, sequence);
      });
      return at;
    }

    async Task OnlyHistory(string reason, bool week = true)
    {
      using var peer = await Connect(week);
      var page = await peer.Exchange(cursor);
      Check(page.Items.Length == 1 && page.Items[0].Historical && page.Items[0].Sequence == cursor + 1, reason);
      cursor++;
    }

    using (await Connect()) { } // Interrupted immediately after capability negotiation.
    await Copy();
    await OnlyHistory("probes alone cannot authorize desktop catch-up");
    long copied = await Copy(16, delayed: true);
    using (var peer = await Connect())
    {
      var first = await peer.Exchange(cursor);
      Check(first.Items.Length == 8 && first.Items.All(i => i.Historical), "a full page can hide a newer copy");
      cursor += 8;
      var last = await peer.Exchange(cursor);
      Check(last.Items.Length == 8 && last.Items.Take(7).All(i => i.Historical) &&
        !last.Items[7].Historical && last.Items[7].CreatedAt == copied && last.Items[7].Sequence == cursor + 8,
        "only the original time and generation of the final queued copy can be resumed");
      Check((await peer.Exchange(cursor)).Items.All(i => i.Historical), "cannot replay the reconnect exception");
      cursor += 8;
      Check((await peer.Exchange(cursor)).Items.Length == 0, "exact multiple ends with empty drain");
    }
    await Copy(race: true);
    await OnlyHistory("equal timestamps cannot substitute for clipboard generation");
    await Copy();
    Clipboard.SetText("晚于入队且监测通知尚未到达");
    await OnlyHistory("a newer unobserved clipboard change wins");
    await Copy(age: 31000);
    await OnlyHistory("an expired copy cannot be resumed");
    await Copy();
    session.Suspend(true, false);
    Check(sync.Blocked && Listeners().Length == 0, "locked desktop never keeps a listener");
    session.Suspend(false, false);
    await OnlyHistory("a copy from before Windows locked is never resumed");
    await Until(() => !sync.Online, "closed before simulated PC sleep");
    session.Suspend(true, true);
    session.Suspend(false, true);
    var captured = new TaskCompletionSource<CapturedItem?>(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var monitor = new ClipboardMonitor(new CapturePolicy(), item =>
    {
      captured.TrySetResult(item);
      return Task.CompletedTask;
    }, _ => captured.TrySetResult(null)))
    {
      monitor.ClipboardChanged += sync.ClipboardChanged;
      await monitor.StartAsync();
      await Task.Delay(30);
      File.WriteAllBytes(Folder + ".web-resume", Array.Empty<byte>());
      await Until(() => captured.Task.IsCompleted, "browser notification after wake");
      var browser = await captured.Task;
      Check(browser?.Text == "浏览器合成文字", "independent browser copy after wake");
      await data.Execute(db => sync.Record(db, browser!));
    }
    using (var awake = await Connect())
    {
      var page = await awake.Exchange(cursor);
      Check(page.Items.Length == 1 && !page.Items[0].Historical &&
        page.Items[0].Sequence == cursor + 1 && page.Items[0].Text == "浏览器合成文字",
        "fresh copy after Windows wake before phone poll");
      cursor++;
    }
    await Copy();
    sync.Configure(false, false);
    sync.Configure(true, false);
    await OnlyHistory("listener restart discards eligibility");
    await Copy();
    await OnlyHistory("older peers retain historical delivery", week: false);
    await sync.ForgetAsync();
  }

  private static void CheckLiveCopies()
  {
    Check(LiveCopies.ClockStable(1000, 4500, 3000) && LiveCopies.ClockStable(1000, 3500, 3000) &&
      !LiveCopies.ClockStable(1000, 4501, 3000) && !LiveCopies.ClockStable(1000, 3499, 3000),
      "clock adjustments beyond +/-500 ms require a new connection");
    static SyncText Item(long at) => new(1, at, "实时文本", false);
    var none = Array.Empty<SyncText>();
    var copies = new LiveCopies(1000, 1);
    Check(copies.Select(1100, 1, 0, 0, Item(1000), false, none) == null, "handshake boundary");
    Check(copies.Select(1200, 2, 1100, 0, Item(1100), false, none) == null, "desktop wins ties");
    Check(copies.Select(1300, 3, 1200, 0, Item(1201), false, none)?.CreatedAt == 1201,
      "later phone copy beats a desktop copy in the same exchange");
    copies.Written(4);
    Check(copies.Select(1400, 4, 1300, 0, Item(1250), false, none)?.CreatedAt == 1250,
      "automatic write notification is not a new desktop copy");
    Check(copies.Select(1500, 4, 1300, 0, Item(1240), false, none) == null, "older phone packet");
    Check(copies.Select(1600, 5, 0, 0, Item(1550), false, none) == null,
      "unknown local generation protects a pending user copy");
    var outgoing = Enumerable.Repeat(Item(1650), 8).ToArray();
    Check(copies.Select(1700, 5, 0, 0, Item(1690), false, outgoing) == null &&
      copies.Select(1800, 5, 0, 0, Item(1680), true, none) == null &&
      copies.Select(1900, 5, 0, 0, null, false, none)?.CreatedAt == 1690 &&
      copies.Select(2000, 5, 0, 0, null, false, none) == null, "drain both directions once");
    Check(copies.Select(2100, 5, 0, 0, Item(2050), true, none) == null &&
      copies.Select(2200, 6, 2060, 0, null, false, none) == null, "desktop copy during drain");
    Check(copies.Select(2300, 6, 2060, 0, Item(2801), false, none) == null &&
      copies.Select(33000, 6, 2060, 0, Item(2999), false, none) == null,
      "reject future clock skew and stale records");
    Check(copies.Select(34000, 6, 2060, 0, Item(33000), true, none) == null &&
      copies.Select(35000, 6, 2060, long.MaxValue, null, false, none) == null &&
      copies.Select(36000, 6, 2060, 0, null, false, none) == null, "revocation discards pending writes");

    static LiveCopies Resumed() => new(40000, 9, new LiveCopies.Checkpoint(9, 100, 200, 40000));
    static SyncText Earlier(long at) => new(2, at, "合成补写", false, reconnect: true);
    Check(Resumed().Select(40000, 9, 0, 0, Earlier(10000), false, none) != null &&
      Resumed().Select(40001, 9, 0, 0, Earlier(10000), false, none) == null, "30s inclusive boundary");
    Check(Resumed().Select(40000, 10, 39900, 0, Earlier(39900), false, none) == null &&
      Resumed().Select(40000, 10, 0, 0, Earlier(39999), false, none) == null &&
      Resumed().Select(40000, 9, 0, 39900, Earlier(39899), false, none) == null,
      "tie, unknown local generation and re-enabled switch all protect the local copy");
    Check(Resumed().Select(40000, 9, 0, 0, Item(39999), false, none) == null,
      "an unflagged pre-greeting copy cannot borrow the reconnect exception");
    var expiry = Resumed();
    Check(expiry.Select(40000, 9, 0, 0, Earlier(10001), true, none) == null && expiry.Pending &&
      expiry.Select(40002, 9, 0, 0, null, false, none) == null && expiry.SkipReason?.Contains("30 秒") == true,
      "the final page must recheck the original copy time");
  }

  private static void CheckWeek(AppFiles files)
  {
    const int size = WeekDiagnostics.Size;
    const long start = 30000000L * 60000;
    long now = start;
    var path = Path.Combine(files.DataDirectory, "sync-week.json");
    int[] remote = new int[size];
    remote[0] = (int)(start / 60000);
    remote[9] = 2;
    using (var week = new WeekDiagnostics(files, () => now, () => now - start))
    {
      week.Restore();
      week.Heartbeat();
      week.Count(WeekEvent.Queued);
      Check(!week.HasRecord && !week.Receive(remote) && !File.Exists(path), "diagnostics off without consent");
      Check(week.Start() && !week.Start() && week.WantsPhone, "opt in once");
      week.Heartbeat();
      now += 11000;
      week.Heartbeat();
      week.Disconnect(true);
      now += 35000;
      week.Heartbeat();
      week.Count(WeekEvent.Incoming, 2);
      week.Count(WeekEvent.Resumed);
      Check(week.Receive(remote) && !week.Receive(remote), "receive once, no double counting");
      var saved = week.Snapshot()!;
      Check(saved.Length == size * 2 && saved[2] == 11 && saved[3] == 1 && saved[4] == 1 &&
        saved[6] == 2 && saved[8] == 1 && saved[size + 9] == 2, "authenticated time, drops and directional counters");
      remote[9] = 1;
      Check(!week.Receive(remote) && week.Snapshot()![size + 9] == 2, "stale phone snapshot ignored");
      remote[9] = 3;
      remote[20] = 1;
      Check(!week.Receive(remote) && !WeekFile.Valid(remote, true), "future day rejected");
      remote[20] = 0;
      remote[2] = -1;
      Check(!week.Receive(remote), "negative count rejected");
      remote[2] = 0;
      remote[3] = 86401;
      Check(!week.Receive(remote), "impossible online duration rejected");
      remote[3] = 0;
      now = start + 86400000;
      week.Count(WeekEvent.Busy);
      Check(week.Snapshot()![2 + 16 + 11] == 1, "next day receives next bucket");
    }
    var raw = File.ReadAllText(path);
    Check(raw.Length < 8192 && raw.StartsWith("{\"version\":1,\"desktop\":[") &&
      raw.Contains("],\"phone\":["), "fixed week file");
    using (var week = new WeekDiagnostics(files, () => now, () => now - start))
    {
      week.Restore();
      Check(!week.Failed && week.Snapshot()![size + 9] == 2, "desktop restart keeps original week");
      now = start + 604800000L - 2000;
      week.Count(WeekEvent.Written);
      now += 3000;
      week.Count(WeekEvent.Written);
      int[] last = week.Snapshot()!;
      Check(last[1] == 10080 && last[2 + 96 + 5] == 1, "stop at seven days across restart");
      remote[1] = 10080;
      Check(week.WantsPhone && week.Receive(remote) && !week.WantsPhone, "accept final late phone summary only");
      Check(week.Clear() && !week.HasRecord && !File.Exists(path), "stop deletes both summaries");
    }
    File.WriteAllText(path, raw + "unexpected");
    using (var damaged = new WeekDiagnostics(files, () => now))
    {
      damaged.Restore();
      Check(damaged.Failed && !damaged.WantsPhone && !damaged.Start() && damaged.Clear(),
        "damaged file cannot silently re-enable recording");
    }
    using var frame = new MemoryStream();
    using var output = new BinaryWriter(frame, Encoding.UTF8, true);
    output.Write((byte)0);
    output.Write((byte)1);
    foreach (int n in remote) output.Write(IPAddress.HostToNetworkOrder(n));
    output.Write((byte)2);
    frame.Position = 0;
    using var input = new BinaryReader(frame);
    Check(SyncProtocol.ReceiveWeek(input) == null && SyncProtocol.ReceiveWeek(input)!.SequenceEqual(remote),
      "weekly extension has fixed width and byte order");
    bool invalid = false;
    try { SyncProtocol.ReceiveWeek(input); } catch (InvalidDataException) { invalid = true; }
    Check(invalid, "unexpected extension cannot become a history record");
  }

  private static void CheckCodeFlags()
  {
    static bool Rejected(long after, byte flag, bool negotiated, bool reconnect = false,
      bool startup = false, byte? leading = null)
    {
      using var frame = new MemoryStream();
      using var output = new BinaryWriter(frame, Encoding.UTF8, true);
      output.Write(IPAddress.HostToNetworkOrder(after));
      output.Write((byte)(leading.HasValue ? 2 : 1));
      void Row(long sequence, byte bits)
      {
        output.Write(IPAddress.HostToNetworkOrder(sequence));
        output.Write(IPAddress.HostToNetworkOrder(LanSync.Now));
        output.Write(bits);
        output.Write(IPAddress.HostToNetworkOrder(4));
        output.Write(Encoding.ASCII.GetBytes((bits & 2) == 0 ? "text" : "6482"));
      }
      if (leading.HasValue) Row(1, leading.Value);
      Row(2, flag);
      frame.Position = 0;
      using var input = new BinaryReader(frame);
      try { SyncProtocol.Receive(input, negotiated, reconnect, startup); return false; }
      catch (InvalidDataException) { return true; }
    }
    Check(Rejected(0, 2, false) && Rejected(0, 3, false) && Rejected(0, 4, true) &&
      Rejected(long.MaxValue, 0, false) && Rejected(SyncProtocol.WeekProbe, 0, true, true),
      "unknown and unnegotiated flags or non-empty probes must fail");
    Check(!Rejected(0, 4, true, true) && !Rejected(0, 6, true, true) &&
      Rejected(0, 5, true, true) && Rejected(0, 7, true, true) && Rejected(long.MaxValue - 1, 0, true),
      "only negotiated reconnect copies with no historical bit are allowed");
    Check(Rejected(0, 8, true, true) && Rejected(long.MaxValue - 3, 0, true, true, true) &&
      !Rejected(0, 8, true, true, true, 1), "startup requires a separate empty probe");
    Check(Rejected(0, 9, true, true, true) && Rejected(0, 10, true, true, true) &&
      Rejected(0, 12, true, true, true) && Rejected(0, 16, true, true, true),
      "startup flag cannot be combined or extended");
    Check(Rejected(0, 8, true, true, true, 8) && Rejected(0, 0, true, true, true, 8) &&
      Rejected(0, 8, true, true, true, 4), "startup must be the only exception and end its page");
  }

  private static string PasteIntoEditor()
  {
    // A separate native EDIT control reads the Windows clipboard via WM_PASTE.
    // No key injection, foreground activation or history item selection.
    using var editor = new System.Windows.Forms.TextBox();
    editor.Paste();
    return editor.Text;
  }

  [System.Runtime.InteropServices.DllImport("user32.dll")]
  private static extern bool OpenClipboard(IntPtr owner);
  [System.Runtime.InteropServices.DllImport("user32.dll")]
  private static extern bool CloseClipboard();
  [System.Runtime.InteropServices.DllImport("user32.dll")]
  private static extern bool EmptyClipboard();

  private static async Task CheckContention(IntPtr owner, int milliseconds, SyncWriteStatus expected)
  {
    Clipboard.SetText("占用前的合成文字");
    uint sequence = ClipboardWriter.CurrentSequence;
    var locked = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var other = Task.Run(() =>
    {
      bool opened = OpenClipboard(IntPtr.Zero);
      locked.SetResult(opened);
      if (!opened) return;
      try
      {
        System.Threading.Thread.Sleep(milliseconds);
        if (expected == SyncWriteStatus.Changed && !EmptyClipboard()) throw new InvalidOperationException();
      }
      finally { CloseClipboard(); }
    });
    Check(await locked.Task, "isolated lock acquired");
    using var request = new ClipboardRequest(800);
    var result = await ClipboardWriter.WriteSyncedTextAsync(owner, "占用后的远端更新", () => true, sequence, request);
    await other;
    Check(result.Status == expected, "bounded clipboard contention: " + expected);
    string expectedText = expected == SyncWriteStatus.Updated ? "占用后的远端更新" :
      expected == SyncWriteStatus.Changed ? "" : "占用前的合成文字";
    Check(PasteIntoEditor() == expectedText, "only an unchanged clipboard may retry");
  }

  private static void SetBrowserText(string sample = "浏览器合成文字", string? extra = null)
  {
    var item = new DataObject();
    item.SetText(sample);
    item.SetData(DataFormats.Html, "<b>Sample</b>", false);
    foreach (var name in new[] { "Chromium Web Custom MIME Data Format",
      "Chromium internal source RFH token", "Chromium internal source URL", extra })
      if (name != null) item.SetData(name, new MemoryStream(new byte[4]), false);
    Clipboard.SetDataObject(item, true);
    Check(Clipboard.ContainsText() && Clipboard.ContainsData(DataFormats.Html) &&
      Clipboard.ContainsData("Chromium Web Custom MIME Data Format") &&
      Clipboard.ContainsData("Chromium internal source RFH token") &&
      Clipboard.ContainsData("Chromium internal source URL"), "browser format fixture");
  }

  private static void SetMarkedText(string text, uint value, params string[] formats)
  {
    var item = new DataObject();
    item.SetText(text);
    foreach (var format in formats)
      item.SetData(format, new MemoryStream(BitConverter.GetBytes(value)), false);
    Clipboard.SetDataObject(item, true);
    Check(Clipboard.ContainsText() && formats.All(Clipboard.ContainsData), "text and markers must coexist");
  }

  private static async Task CheckSyncReplacements()
  {
    var owner = await ClipboardWriter.GetOwnerAsync();
    await CheckContention(owner, 350, SyncWriteStatus.Updated);
    await CheckContention(owner, 900, SyncWriteStatus.Busy);
    await CheckContention(owner, 150, SyncWriteStatus.Changed);
    async Task Protect(string reason, CapturePolicy? policy = null, Func<bool>? current = null,
      bool allowCodes = false, SyncWriteStatus? expected = null)
    {
      uint before = ClipboardWriter.CurrentSequence;
      using var request = new ClipboardRequest(1000);
      var result = await ClipboardWriter.WriteSyncedTextAsync(owner, "隔离远端更新", current ?? (() => true),
        before, request, policy, allowCodes);
      Check(result.Sequence == 0 && ClipboardWriter.CurrentSequence == before &&
        (expected == null || result.Status == expected), reason);
    }

    async Task Replace(string reason, bool allowCodes = false)
    {
      uint before = ClipboardWriter.CurrentSequence;
      using var request = new ClipboardRequest(1000);
      var written = await ClipboardWriter.WriteSyncedTextAsync(owner, "新的远端文字", () => true,
        before, request, allowCodes: allowCodes);
      Check(written.Sequence != 0 && written.Sequence != before && written.Status == SyncWriteStatus.Updated &&
        PasteIntoEditor() == "新的远端文字", reason);
    }

    Clipboard.Clear();
    await Replace("empty clipboard may receive text");
    SetBrowserText();
    await Replace("ordinary phone text can replace rich browser text");
    SetBrowserText(extra: "WebKit Smart Paste Format");
    await Replace("browser smart paste hint is not a separate payload");
    SetBrowserText(extra: "CanUploadToCloudClipboard");
    await Protect("browser opt-out", expected: SyncWriteStatus.Protected);
    SetBrowserText(extra: "Private Test Format");
    await Protect("unknown browser sidecar", expected: SyncWriteStatus.UnknownFormat);
    SetBrowserText(extra: "Preferred DropEffect");
    await Protect("browser file drop", expected: SyncWriteStatus.FileOperation);
    SetBrowserText("password=sample");
    await Protect("browser protected text", expected: SyncWriteStatus.Protected);
    SetMarkedText("无网页富文本格式", 1, "Chromium Web Custom MIME Data Format", "Chromium internal source URL");
    await Protect("custom web data without HTML", expected: SyncWriteStatus.UnknownFormat);
    SetMarkedText("无来源格式", 1, "Chromium Web Custom MIME Data Format");
    await Protect("custom web data without context", expected: SyncWriteStatus.UnknownFormat);
    SetMarkedText("本机合成文字", 1, "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard");
    await Replace("explicit permission from both Windows flags");
    foreach (var format in new[] { "CanIncludeInClipboardHistory", "CanUploadToCloudClipboard" })
    {
      SetMarkedText("普通样本", 1, format);
      await Replace("explicit permission should not block the next phone text: " + format);
      SetMarkedText("默认保护异常值", 2, format);
      await Protect("invalid permission " + format);
      SetMarkedText("仍需保护", 1, format, "ExcludeClipboardContentFromMonitorProcessing");
      await Protect("permission cannot override privacy exclusion");
      SetMarkedText("普通样本", 1, format, "Private Test Format");
      await Protect("permission cannot override an opaque format");
    }
    foreach (string format in new[] { DataFormats.Html, DataFormats.Rtf, "PNG" })
    {
      var rich = new DataObject();
      rich.SetText("现有的文字");
      if (format == "PNG") rich.SetData(format, new MemoryStream(new byte[4]), false);
      else rich.SetData(format, format == DataFormats.Html ? "<b>Sample</b>" : @"{\rtf1 Sample}", false);
      Clipboard.SetDataObject(rich, true);
      Check(Clipboard.ContainsData(format) && Clipboard.ContainsText(), "text fallback for " + format);
      await Replace("checked text with " + format + " may be replaced");
    }
    foreach (string format in new[] { "ExcludeClipboardContentFromMonitorProcessing", "CanIncludeInClipboardHistory",
      "CanUploadToCloudClipboard", "Clipboard Viewer Ignore", "Preferred DropEffect", "FileGroupDescriptorW",
      "Private Test Format" })
    {
      var marked = new DataObject();
      marked.SetText("附带格式的文字");
      marked.SetData(format, new MemoryStream(new byte[4]), false);
      Clipboard.SetDataObject(marked, true);
      Check(Clipboard.ContainsData(format) && Clipboard.ContainsText(), "test item offers both text and " + format);
      await Protect("sync must preserve " + format);
    }
    var drop = new DataObject();
    drop.SetText("文件的文字替代项");
    drop.SetFileDropList(new System.Collections.Specialized.StringCollection { Path.Combine(Folder, "sample.txt") });
    Clipboard.SetDataObject(drop, true);
    Check(Clipboard.ContainsFileDropList() && Clipboard.ContainsText(), "file clipboard fixture");
    await Protect("sync must not disrupt a file operation");
    Clipboard.SetImage(System.Windows.Media.Imaging.BitmapSource.Create(1, 1, 96, 96,
      System.Windows.Media.PixelFormats.Bgra32, null, new byte[4], 4));
    Check(Clipboard.ContainsImage() && !Clipboard.ContainsText(), "WPF image without fallback text");
    await Replace("a newer text may replace an image");
    Clipboard.SetText("验证码 624971");
    await Protect("sync must preserve protected text");
    await Replace("explicit authorization permits replacing an old code", allowCodes: true);
    var mixed = new DataObject();
    mixed.SetText("验证码 624971\npassword=sample");
    mixed.SetData(DataFormats.Html, "<b>Sample</b>", false);
    Clipboard.SetDataObject(mixed, true);
    await Protect("rich text with a credential is protected even with code permission", allowCodes: true);
    uint stale = ClipboardWriter.CurrentSequence;
    Clipboard.SetText("本机普通合成文本");
    using (var outdated = new ClipboardRequest(1000))
      Check((await ClipboardWriter.WriteSyncedTextAsync(owner, "晚到的旧文字", () => true, stale, outdated))
        .Status == SyncWriteStatus.Changed &&
        Clipboard.GetText() == "本机普通合成文本", "a newer local copy wins even for plain text");
    using (var process = System.Diagnostics.Process.GetCurrentProcess())
      await Protect("sync honors the user's application exclusions", new CapturePolicy(excluded: process.ProcessName));
    int uiThread = Environment.CurrentManagedThreadId;
    await Protect("sync must recheck authorization on the writer thread",
      current: () => Environment.CurrentManagedThreadId == uiThread);
    uint ordinary = ClipboardWriter.CurrentSequence;
    using (var revoked = new ClipboardRequest(1000))
    {
      bool Stop()
      {
        if (Environment.CurrentManagedThreadId != uiThread) revoked.Cancel();
        return true;
      }
      Check((await ClipboardWriter.WriteSyncedTextAsync(owner, "不能写入", Stop, ordinary, revoked)).Sequence == 0 &&
        ClipboardWriter.CurrentSequence == ordinary, "request cancellation under the lock must abort");
    }
    using (var active = new ClipboardRequest(1000))
      Check((await ClipboardWriter.WriteSyncedTextAsync(owner, "实时普通文本", () => true, ordinary, active)).Sequence != 0 &&
        Clipboard.GetText() == "实时普通文本", "ordinary OLE text may be replaced");

    uint own = await ClipboardWriter.WriteTextAsync(owner, "贴友写入的普通文本", () => true);
    Check(own != 0, "own clipboard fixture");
    using var consent = new ClipboardRequest(1000);
    var result = await ClipboardWriter.WriteSyncedTextAsync(owner, "隔离远端普通文本", () => true, own, consent);
    Check(result.Sequence != 0 && Clipboard.GetText() == "隔离远端普通文本", "own text may update despite loop guards");
    Log.WriteLine("PASS sync replacement of empty, image, rich and own text; protection of files, secrets and newer copies");
  }

  // Speak the mobile wire format independently of the server encoder and parser.
  private sealed class LabPhone : IDisposable
  {
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private readonly TcpClient _client = new() { ReceiveTimeout = 5000, SendTimeout = 5000, NoDelay = true };
    private readonly SslStream _tls;
    private readonly BinaryReader _input;
    private bool _week;
    public bool Accepted { get; }

    public static Task<LabPhone> ConnectAsync(byte[] pin, byte[]? offer, byte[] key) =>
      Task.Run(() => new LabPhone(pin, offer, key));

    private LabPhone(byte[] pin, byte[]? offer, byte[] key)
    {
      try
      {
        _client.Connect(IPAddress.Loopback, SyncIdentity.Port);
        _tls = new SslStream(_client.GetStream(), false, (_, certificate, _, _) =>
        {
          using var sha = SHA256.Create();
          return certificate != null && sha.ComputeHash(certificate.GetRawCertData()).SequenceEqual(pin);
        });
        _tls.AuthenticateAsClient("tieu.local", null, SslProtocols.Tls12, false);
        _input = new BinaryReader(_tls, Utf8, true);
        using var output = new BinaryWriter(_tls, Utf8, true);
        output.Write(new byte[] { 0x54, 0x53, 0x55, 0x31 });
        output.Write((byte)(offer == null ? 0 : 1));
        if (offer != null) output.Write(offer);
        output.Write(key);
        Accepted = _input.ReadByte() == 1;
        if (Accepted)
          Check(Math.Abs(IPAddress.NetworkToHostOrder(_input.ReadInt64()) - LanSync.Now) < 5000, "server clock");
      }
      catch { _client.Close(); throw; }
    }

    public Task<(long Cursor, SyncText[] Items)> Exchange(long after, params SyncText[] items) => Task.Run(() =>
    {
      using var output = new BinaryWriter(_tls, Utf8, true);
      output.Write(IPAddress.HostToNetworkOrder(after));
      output.Write((byte)items.Length);
      foreach (var item in items)
      {
        byte[] bytes = Utf8.GetBytes(item.Text);
        output.Write(IPAddress.HostToNetworkOrder(item.Sequence));
        output.Write(IPAddress.HostToNetworkOrder(item.CreatedAt));
        output.Write((byte)((item.Historical ? 1 : 0) | (item.VerificationCode ? 2 : 0) |
          (item.Reconnect ? 4 : 0) | (item.Startup ? 8 : 0)));
        output.Write(IPAddress.HostToNetworkOrder(bytes.Length));
        output.Write(bytes);
      }
      if (_week) output.Write((byte)0);
      long cursor = IPAddress.NetworkToHostOrder(_input.ReadInt64());
      int count = _input.ReadByte();
      if (count > 8) throw new InvalidDataException();
      var page = new SyncText[count];
      for (int i = 0; i < count; i++)
      {
        long sequence = IPAddress.NetworkToHostOrder(_input.ReadInt64());
        long stamp = IPAddress.NetworkToHostOrder(_input.ReadInt64());
        int flag = _input.ReadByte();
        int size = IPAddress.NetworkToHostOrder(_input.ReadInt32());
        if (flag > 1 || size is < 1 or > 16384) throw new InvalidDataException();
        byte[] bytes = _input.ReadBytes(size);
        if (bytes.Length != size) throw new EndOfStreamException();
        page[i] = new SyncText(sequence, stamp, Utf8.GetString(bytes), flag == 1);
      }
      if (_week) Check(_input.ReadByte() <= (after == long.MaxValue - 3 ? 0 : 1), "invalid diagnostic request");
      else if (after == long.MaxValue - 2 && cursor == long.MaxValue) _week = true;
      return (cursor, page);
    });

    public void Dispose()
    {
      _input.Dispose();
      _tls.Dispose();
      _client.Close();
    }
  }
}
