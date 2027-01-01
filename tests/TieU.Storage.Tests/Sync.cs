using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using TieU.Storage;

namespace TieU.Storage.Tests;

internal static partial class Program
{
  static bool AllowSync(string text, string source) => text != "跳过的内容" && source != "Exclude";

  static void SyncRoundTrip()
  {
    string file = Temp("sync 双向.db");
    const string live = "  中文 📝\r\n  \t\n";
    const string url = "https://example.invalid/sync";
    long local;
    using (var pc = new ClipStore(file))
    using (var phone = new ClipStore(Temp("sync-phone.db")))
    {
      Check(!pc.SyncActive && pc.SyncCursor == 0);
      pc.RecordSyncedText("跳过的内容", "Editor", Now);
      Check(pc.ReadSync(0, AllowSync).Count == 0);
      Reject<InvalidOperationException>(() => pc.MergeSync(new[] { new SyncText(1, Now, live, true) }, AllowSync));
      Reject<ArgumentException>(() => pc.SetSetting("sync:out", "7"));
      pc.RecordText("排除的来源", "Exclude", Now + 1);
      pc.RecordImage(Decode(Png()), "Shots", Now + 2);
      local = pc.RecordText("置顶", "Editor", Now + 3).Id;
      pc.RecordText(url, "Browser", Now + 4);
      Check(pc.TogglePin(local) && pc.SetNote(local, "私有备注"));
      pc.BeginSync(true, AllowSync);
      phone.BeginSync(false, AllowSync);
      pc.RecordSyncedText(live, "Editor", Now + 5);
      var first = pc.ReadSync(0, AllowSync);
      Check(first.Count == 3 && first[0].Text == "置顶" && first[1].Text == url && first[2].Text == live);
      Check(first[0].Historical && first[1].Historical && !first[2].Historical);
      Check(first[1].CreatedAt == Now + 4 && first[2].Sequence == 3);
      Check(phone.MergeSync(first, AllowSync) == 3 && phone.SyncCursor == 3);
      Check(phone.ReadSync(0, AllowSync).Count == 0 && pc.ReadSync(phone.SyncCursor, AllowSync).Count == 0);
      Check(phone.Find(new ClipQuery()).All(x => x.Source == "手机" && !x.Pinned && x.Note == ""));
      Check(phone.Count(new ClipQuery { Filter = ClipFilter.Link }) == 1);
      var current = phone.Find(new ClipQuery()).First();
      Check(phone.Get(current.Id)!.Text == live);
      phone.Delete(new[] { current.Id });
      Check(phone.MergeSync(first, AllowSync) == 0 && phone.Count(new ClipQuery()) == 2);

      phone.RecordSyncedText("置顶", "Mobile", Now - 1);
      phone.RecordSyncedText("手机独立复制", "Mobile", Now + 6);
      Check(pc.MergeSync(phone.ReadSync(0, AllowSync), AllowSync) == 1 && pc.SyncCursor == 2);
      Check(pc.Get(local) is { CreatedAt: Now + 3, Note: "私有备注", Pinned: true, Source: "Editor" });
      phone.RecordSyncedText("置顶", "Mobile", Now + 7);
      Check(pc.MergeSync(phone.ReadSync(pc.SyncCursor, AllowSync), AllowSync) == 1 && pc.SyncCursor == 3);
      Check(pc.Get(local) is { CreatedAt: Now + 7, Note: "私有备注", Pinned: true, Source: "手机" });
      Check(pc.ReadSync(3, AllowSync).Count == 0);
      pc.RecordSyncedText("离线重启", "Editor", Now + 8);
    }

    using (var pc = new ClipStore(file))
    {
      Check(pc.SyncActive && pc.SyncCursor == 3);
      var next = pc.ReadSync(3, AllowSync).Single();
      Check(next.Text == "离线重启" && next.Sequence == 4);
      pc.RecordSyncedText("离线重启", "Editor", Now + 9);
      Check(pc.ReadSync(3, AllowSync).Single().Sequence == 5);
      pc.BeginSync(false, AllowSync);
      Check(pc.SyncCursor == 0 && pc.ReadSync(0, AllowSync).Count == 0);
      Check(pc.QueueSyncHistory(AllowSync) == 5 && pc.ReadSync(0, AllowSync).All(x => x.Historical));
      pc.ForgetSync();
      pc.ForgetSync();
      Check(!pc.SyncActive && pc.ReadSync(0, AllowSync).Count == 0 && pc.Get(local)!.Pinned);
    }
    Console.WriteLine("PASS sync roundtrip, source filtering, text fidelity, local pins, restart and revocation");
  }

  static void SyncRetention()
  {
    using var store = new ClipStore(Temp("sync-retention.db"));
    for (int i = 0; i < 520; i++)
    {
      var item = store.RecordText("批次" + i, "Local", Now + i);
      if (i == 1 || i == 401) store.TogglePin(item.Id);
    }
    store.BeginSync(true, AllowSync);
    List<SyncText> ReadAll()
    {
      var rows = new List<SyncText>();
      while (rows.Count <= 500)
      {
        var page = store.ReadSync(rows.LastOrDefault()?.Sequence ?? 0, AllowSync);
        if (page.Count == 0) break;
        Check(page.Count <= 8 && page.First().Sequence > (rows.LastOrDefault()?.Sequence ?? 0));
        rows.AddRange(page);
      }
      return rows;
    }
    var first = ReadAll();
    Check(first.Count == 500 && first[0].Text == "批次20" && first[499].Text == "批次519");
    Check(first.Select(x => x.Sequence).SequenceEqual(Enumerable.Range(1, 500).Select(i => (long)i)));
    store.RecordSyncedText("队列上限", "Local", Now + 520);
    var replaced = store.RecordSyncedText("批次22", "Local", Now + 521);
    var second = ReadAll();
    Check(second.Count == 500 && second[0].Text == "批次21" && second.Last().Sequence == 502);
    Check(second.Count(x => x.Text == "批次22") == 1 && !second.Last().Historical);
    var removed = store.Delete(new[] { replaced.Id });
    Check(store.ReadSync(501, AllowSync).Count == 0);
    Check(store.RestoreDeleted(removed) == 1 && store.ReadSync(501, AllowSync).Count == 0);
    Check(store.Expire(Now + 200) == 198); // 1 置顶，22 已刷新时间。
    Check(store.ReadSync(0, AllowSync)[0].Text == "批次200");
    store.ClearUnpinned();
    Check(store.ReadSync(0, AllowSync).Single().Text == "批次401");
    store.RecordSyncedText("不能发出", "Local", Now + 522);
    store.RecordText("不能发出", "Exclude", Now + 523);
    Check(store.ReadSync(502, (_, _) => true).Count == 0);
    store.RecordSyncedText("临时排除", "Local", Now + 524);
    Check(store.ReadSync(502, (_, _) => false).Count == 0 && store.ReadSync(502, AllowSync).Count == 0);
    Console.WriteLine("PASS sync queue bound, chronological paging, deduplication, delete, undo, expire and policy changes");
    SyncOutboundCutoff();
  }

  static void SyncOutboundCutoff()
  {
    using var store = new ClipStore(Temp("sync-outbound-cutoff.db"));
    long pinned = store.RecordText("过期但置顶", "Local", Now - 2).Id;
    store.RecordText("旧历史", "Local", Now - 1);
    for (int i = 0; i < 8; ++i) store.RecordText("有效" + i, "Local", Now + i);
    store.BeginSync(true, AllowSync);
    store.TogglePin(pinned);
    store.RecordSyncedText("滞后的实时项", "Local", Now - 1);
    var first = store.ReadSync(0, AllowSync, since: Now);
    Check(first.Count == 8 && first[0].Text == "过期但置顶" && first[1].CreatedAt == Now);
    // 首批之外的过期引用也应清除。放宽保留期时不得意外补发。
    Check(store.ReadSync(first.Last().Sequence, AllowSync).Single().Text == "有效7");
    Check(store.ReadSync(0, AllowSync).Select(x => x.Sequence).SequenceEqual(first.Select(x => x.Sequence)));
    store.TogglePin(pinned);
    Check(store.ReadSync(0, AllowSync, Now).First().Text == "有效0");
    Check(store.ReadSync(0, AllowSync).First().Text == "有效0" && store.Count(new ClipQuery()) == 11);
    Console.WriteLine("PASS outbound retention before cleanup, current pins, cutoff boundary and permanent queue pruning");
  }

  static void SyncValidation()
  {
    using var store = new ClipStore(Temp("sync-validation.db"));
    string limit = new string('界', 5461) + "a";
    store.BeginSync(false, AllowSync);
    store.RecordSyncedText(limit, "Editor", Now);
    store.RecordSyncedText(limit + "b", "Editor", Now + 1);
    Check(store.Count(new ClipQuery()) == 2 && store.ReadSync(0, AllowSync).Single().Text == limit);
    Reject<ArgumentOutOfRangeException>(() => store.ReadSync(-1, AllowSync));
    var first = new SyncText(1, Now, "必须回滚", false);
    Reject<ArgumentException>(() => store.MergeSync(new[] { first, new SyncText(2, Now, "\ud800", false) }, AllowSync));
    Reject<InvalidDataException>(() => store.MergeSync(new[] { first, new SyncText(2, Now, limit + "b", false) }, AllowSync));
    Reject<InvalidDataException>(() => store.MergeSync(new[] { first, first }, AllowSync));
    Reject<InvalidDataException>(() => store.MergeSync(new[] { first, new SyncText(2, 0, "零时刻", true) }, AllowSync));
    Reject<InvalidDataException>(() => store.MergeSync(new[] { new SyncText(long.MaxValue, Now, "异常序号", false) }, AllowSync));
    Reject<InvalidDataException>(() => store.MergeSync(new[] { new SyncText(1, Now, "  \t", false) }, AllowSync));
    Reject<ArgumentOutOfRangeException>(() => store.MergeSync(Enumerable.Repeat(first, 9).ToArray(), AllowSync));
    Reject<InvalidOperationException>(() => store.BeginSync(true, (_, _) => throw new InvalidOperationException()));
    Check(store.SyncCursor == 0 && store.Count(new ClipQuery()) == 2 && store.ReadSync(0, AllowSync).Single().Text == limit);
    Check(store.MergeSync(new[] { first, new SyncText(12, Now + 5, "跳过的内容", false) }, AllowSync, Now + 1) == 0);
    Check(store.SyncCursor == 12 && store.Count(new ClipQuery()) == 2);
    Check(store.MergeSync(new[] { first, new SyncText(14, Now, "新记录", false) }, AllowSync) == 1);
    Check(store.SyncCursor == 14 && store.Count(new ClipQuery()) == 3 && store.ReadSync(1, AllowSync).Count == 0);
    store.RecordSyncedText("零时刻", "Editor", 0);
    store.RecordSyncedText("  \t\r\n", "Editor", Now);
    Check(store.ReadSync(1, AllowSync).Count == 0 && store.QueueSyncHistory(AllowSync) == 2);
    var bounds = new[] { new SyncText(15, Now + 300000, "上界", false),
      new SyncText(16, Now + 300001, "设备时钟过快", false) };
    Check(store.MergeSync(bounds, AllowSync, Now, Now + 300000) == 1 && store.SyncCursor == 16);
    Check(store.MergeSync(bounds, AllowSync) == 0 && store.Count(new ClipQuery { Text = "设备时钟过快" }) == 0);
    Check(store.MergeSync(new[] { new SyncText(17, Now, "614233", false, true) }, AllowSync) == 0
      && store.SyncCursor == 17);
    var mixed = new[] { new SyncText(18, Now, "615333", false), new SyncText(19, Now, "615333", true, true) };
    Check(store.MergeSync(mixed, (_, _) => false, allowVerificationCode: AllowSync) == 1
      && store.SyncCursor == 19 && store.Count(new ClipQuery { Text = "615333" }) == 1);
    var burst = new[] {
      new SyncText(20, Now + 20, "同一毫秒较早序号", false),
      new SyncText(21, Now + 20, "同一毫秒较晚序号", false),
      new SyncText(22, Now + 19, "乱序到达", false),
      new SyncText(23, Now + 21, "补传的历史", true),
      new SyncText(24, Now + 22, "跳过的内容", false),
      new SyncText(25, Now + 23, "未授权验证码", false, true),
      new SyncText(26, Now + 501, "时钟异常只入历史", false),
      new SyncText(27, Now + 30, "上界", false)
    };
    var page = store.MergeSyncPage(burst, AllowSync, liveUntil: Now + 500);
    Check(page.Count == 5 && page.Latest == burst[1] && store.SyncCursor == 27);
    Check(store.MergeSyncPage(burst, AllowSync).Latest == null);
    Console.WriteLine("PASS sync byte limits, skipped sequences, atomic rollback, retention cutoff and replay");
  }

  static void SyncBackups()
  {
    using var store = new ClipStore(Temp("sync-backup-src.db"));
    const string binding = "1234567890ab1234567890abcdef1234";
    store.BeginSync(false, AllowSync, binding);
    Reject<ArgumentException>(() => store.BeginSync(false, AllowSync, binding.ToUpperInvariant()));
    Check(store.GetSetting("sync:binding") == binding);
    store.RecordSyncedText("真正历史", "Editor", Now);
    store.MergeSync(new[] { new SyncText(3, Now, "接收历史", true) }, AllowSync);
    var backup = Temp("sync-backup.db");
    store.Backup(backup);
    using (var check = OpenFile(backup))
    using (var cmd = check.CreateCommand())
    {
      cmd.CommandText = "SELECT count(*) FROM settings WHERE key GLOB 'sync:*'";
      Check(Convert.ToInt64(cmd.ExecuteScalar()) == 0);
    }
    Check(store.SyncCursor == 3 && store.ReadSync(0, AllowSync).Count == 1);
    store.ForgetSync();
    Check(store.GetSetting("sync:binding") == null);
    using var target = new ClipStore(Temp("sync-backup-target.db"));
    target.BeginSync(false, AllowSync);
    target.RecordSyncedText("原来队列", "Other", Now + 1);
    target.MergeSync(new[] { new SyncText(9, Now + 2, "本机历史", true) }, AllowSync);
    Check(target.Import(backup, Temp("sync-backup-before.db"), Decode).Added == 2);
    Check(target.GetSetting("sync:binding") == null && target.SyncCursor == 9
      && target.ReadSync(0, AllowSync).Single().Text == "原来队列");
    Console.WriteLine("PASS sync metadata stripped from backup, preserved local pairing and no automatic import upload");
  }
}
