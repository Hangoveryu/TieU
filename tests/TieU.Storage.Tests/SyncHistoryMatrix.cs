using System;
using System.Linq;
using TieU.Storage;

namespace TieU.Storage.Tests;

internal static partial class Program
{
  // 两端都是独立的 Windows 存储实例，不模拟 Android 应用的 500 条本机淘汰策略。
  static void SyncHistoryMatrix()
  {
    foreach (int size in new[] { 0, 1, 8, 9, 500 })
    foreach (bool sendA in new[] { false, true })
    foreach (bool sendB in new[] { false, true })
    {
      string id = $"history-{size}-{sendA}-{sendB}";
      using var a = new ClipStore(Temp(id + "-a.db"));
      using var b = new ClipStore(Temp(id + "-b.db"));
      Seed(a, "A", sendA);
      Seed(b, "B", sendB);
      Transfer(a, b, "A", sendA ? size : 0);
      Transfer(b, a, "B", sendB ? size : 0);
      // 未授权旧历史仍可发送配对以后的新复制。再次核对两个方向均无回传。
      SendLive(a, b, "A");
      SendLive(b, a, "B");
      Check(a.ReadSync(b.SyncCursor, AllowSync).Count == 0 && b.ReadSync(a.SyncCursor, AllowSync).Count == 0);
      Check(a.SyncOutgoing == (sendA ? size : 0) + 1 && b.SyncOutgoing == (sendB ? size : 0) + 1);

      void Seed(ClipStore db, string side, bool include)
      {
        if (size > 0) db.RecordText(Body(side, 0), side, Now - 1); // 重复内容，保留稍后复制的时间。
        for (int i = 0; i < size; i++)
        {
          var item = db.RecordText(Body(side, i), side, Now + i / 3);
          if (i == 0) Check(db.TogglePin(item.Id) && db.SetNote(item.Id, "仅供本机使用"));
        }
        Check(db.Count(new ClipQuery()) == size);
        db.BeginSync(include, AllowSync);
        Check(db.SyncCursor == 0 && db.SyncOutgoing == (include ? size : 0));
      }
    }
    SyncHistoryFilters();
    Console.WriteLine("PASS two Windows stores: 0/1/8/9/500 rows x 4 history consents, page replay and no echo");

    static string Body(string side, int i) =>
      i % 5 == 0 ? $"https://example.invalid/{side}/{i}" : $"  {side} 行 {i} 📝\r\n";

    static void Transfer(ClipStore sender, ClipStore receiver, string side, int expected)
    {
      long own = receiver.SyncOutgoing;
      int before = receiver.Count(new ClipQuery());
      for (int offset = 0; offset < expected; offset += 8)
      {
        var page = sender.ReadSync(receiver.SyncCursor, AllowSync);
        Check(page.Count == Math.Min(8, expected - offset));
        for (int j = 0; j < page.Count; j++)
        {
          int i = offset + j;
          var item = page[j];
          Check(item.Sequence == i + 1 && item.CreatedAt == Now + i / 3 && item.Text == Body(side, i));
          Check(item.Historical && !item.VerificationCode && !item.Reconnect && !item.Startup);
        }
        var applied = receiver.MergeSyncPage(page, AllowSync);
        Check(applied.Count == page.Count && applied.Latest == null && receiver.SyncCursor == offset + page.Count);
        // 模拟提交后的回执丢失，发送方仍从上一次确认处重读。
        var retry = sender.ReadSync(offset, AllowSync);
        Check(retry.Select(x => (x.Sequence, x.CreatedAt, x.Text, x.Historical))
          .SequenceEqual(page.Select(x => (x.Sequence, x.CreatedAt, x.Text, x.Historical))));
        var duplicate = receiver.MergeSyncPage(retry, AllowSync);
        Check(duplicate.Count == 0 && duplicate.Latest == null && receiver.SyncCursor == offset + page.Count);
      }
      Check(sender.ReadSync(receiver.SyncCursor, AllowSync).Count == 0 && receiver.SyncOutgoing == own);
      Check(receiver.Count(new ClipQuery()) == before + expected);
      var rows = receiver.Find(new ClipQuery { Source = "手机" }, 1000);
      Check(rows.Count == expected);
      for (int i = 0; i < expected; i++)
      {
        // 包括同毫秒跨页，按新到旧核对本机最终可见集合。
        var row = rows[expected - i - 1];
        Check(row.Text == Body(side, i) && row.CreatedAt == Now + i / 3 && !row.Pinned && row.Note == "");
      }
    }

    static void SendLive(ClipStore sender, ClipStore receiver, string side)
    {
      string sample = "配对后 " + side;
      sender.RecordSyncedText(sample, side, Now + 1000);
      var page = sender.ReadSync(receiver.SyncCursor, AllowSync);
      Check(page.Count == 1 && !page[0].Historical && page[0].Text == sample);
      var update = receiver.MergeSyncPage(page, AllowSync);
      Check(update.Count == 1 && update.Latest == page[0] && receiver.SyncCursor == page[0].Sequence);
    }
  }

  static void SyncHistoryFilters()
  {
    using var sender = new ClipStore(Temp("history-filter-out.db"));
    string path = Temp("history-filter-in.db");
    // 合成策略只模拟上层明确拒绝的判定，不读取系统剪贴板。
    string limit = new string('界', 5461) + "a";
    sender.RecordText("过期", "Editor", Now - 1);
    sender.RecordText("跳过的内容", "Editor", Now);
    sender.RecordText("应用排除", "Exclude", Now);
    sender.RecordText(limit + "b", "Editor", Now);
    sender.RecordText("发送前撤权", "Editor", Now);
    sender.RecordText("接收方拒绝", "Editor", Now);
    sender.RecordText(limit, "Editor", Now);
    for (int i = 0; i < 8; i++) sender.RecordText("正文" + i, "Editor", Now + i + 1);
    sender.BeginSync(true, AllowSync);
    Check(sender.SyncOutgoing == 12);
    var page = sender.ReadSync(0, (body, _) => body != "发送前撤权", since: Now);
    Check(page.Select(x => x.Sequence).SequenceEqual(Enumerable.Range(3, 8).Select(n => (long)n)));
    Check(page[0].Text == "接收方拒绝" && page[1].Text == limit);
    using (var receiver = new ClipStore(path))
    {
      receiver.BeginSync(false, AllowSync);
      receiver.RecordText("正文0", "Editor", Now + 1000);
      Check(receiver.MergeSync(page, (body, _) => body != "接收方拒绝") == 6);
      Check(receiver.SyncCursor == 10);
    }
    // 游标必须随入库事务持久化。重启后放宽策略不能重发已过滤或已确认的项目。
    using var restored = new ClipStore(path);
    var replay = sender.ReadSync(0, (_, _) => true);
    Check(replay.Select(x => x.Text).SequenceEqual(page.Select(x => x.Text)));
    Check(restored.SyncCursor == 10 && restored.MergeSync(replay, AllowSync) == 0);
    var tail = sender.ReadSync(restored.SyncCursor, AllowSync);
    Check(tail.Count == 2 && restored.MergeSync(tail, AllowSync) == 2 && restored.SyncCursor == 12);
    Check(sender.ReadSync(restored.SyncCursor, AllowSync).Count == 0);
    // 独立注入模拟手机端的验证码标志，默认拒绝后即使开放授权也不能恢复这次来件。
    var code = new SyncText(13, Now + 9, "模拟验证码", true, verificationCode: true);
    Check(restored.MergeSync(new[] { code }, AllowSync) == 0 && restored.SyncCursor == 13);
    Check(restored.MergeSync(new[] { code }, AllowSync, allowVerificationCode: AllowSync) == 0);
    var rows = restored.Find(new ClipQuery());
    Check(rows.Count == 9 && rows[0].Source == "Editor" && rows[0].CreatedAt == Now + 1000);
    var bodies = rows.Select(row => restored.Get(row.Id)!.Text).ToArray();
    Check(bodies.Contains(limit) && Enumerable.Range(0, 8).All(i => bodies.Contains("正文" + i)));
    Check(restored.ReadSync(0, AllowSync).Count == 0);
    Console.WriteLine("PASS history filters, 16 KiB boundary, newer local duplicate and durable rejection cursor");
  }
}
