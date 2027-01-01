using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace TieU.Storage;

public sealed partial class ClipStore
{
  const int SyncBytes = 16 * 1024;
  internal const int SyncBatch = 8;
  const int SyncLimit = 500;
  const string Outgoing = "sync:out";
  const string Incoming = "sync:in";
  const string QueueKey = "'sync:q:'||clips.id||':'||clips.created_at||':'||hex(clips.digest)";

  // 旧库允许日期为零及纯空白内容。它们可在本机保留，但不得阻塞合法的传输批次。
  static bool CanSend(ClipItem item) =>
    item.CreatedAt > 0 && item.ByteCount <= SyncBytes && !string.IsNullOrWhiteSpace(item.Text);

  // 使用现有设置表，保持旧版的严格 schema 校验。引用绑定 ID、时间和摘要，避免
  // 删除后同一编号的另一条记录、旧版导入或编辑被误发。负序号仅在库内表示历史。
  internal static void PrepareSync(SqliteConnection connection)
  {
    connection.Execute("""
      CREATE TEMP TRIGGER IF NOT EXISTS sync_delete AFTER DELETE ON main.clips BEGIN
        DELETE FROM settings WHERE key='sync:q:'||OLD.id||':'||OLD.created_at||':'||hex(OLD.digest);
      END;
      CREATE TEMP TRIGGER IF NOT EXISTS sync_refresh AFTER UPDATE OF created_at,source,digest ON main.clips
      WHEN OLD.created_at<>NEW.created_at OR OLD.source<>NEW.source OR OLD.digest<>NEW.digest BEGIN
        DELETE FROM settings WHERE key='sync:q:'||OLD.id||':'||OLD.created_at||':'||hex(OLD.digest);
      END;
      """);
  }

  public bool SyncActive => db.Value("SELECT 1 FROM settings WHERE key=@key", ("key", Outgoing)) != null;
  public long SyncCursor => SyncActive ? SyncCounter(Incoming) : 0;
  // Includes deleted, filtered and explicit history entries. A page's last
  // visible row alone cannot prove that it was the newest copy.
  internal long SyncOutgoing => SyncCounter(Outgoing);

  long SyncCounter(string key) =>
    long.TryParse(GetSetting(key), NumberStyles.None, CultureInfo.InvariantCulture, out long value)
      ? value : throw new InvalidDataException("同步游标无效，请重新配对。");

  public void BeginSync(bool includeHistory, Func<string, string, bool> allow, string binding = "")
  {
    if (allow == null) throw new ArgumentNullException(nameof(allow));
    if (binding == null || (binding.Length != 0 &&
      (!Guid.TryParseExact(binding, "N", out var id) || id.ToString("N") != binding)))
      throw new ArgumentException("配对标识无效。", nameof(binding));
    using var tx = db.BeginTransaction();
    PrepareSync(db);
    db.Execute("""
      DELETE FROM settings WHERE key GLOB 'sync:*';
      INSERT INTO settings VALUES('sync:out','0'),('sync:in','0');
      """);
    if (binding.Length != 0)
      db.Execute("INSERT INTO settings VALUES('sync:binding',@binding)", ("binding", binding));
    if (includeHistory) EnqueueHistory(allow);
    tx.Commit();
  }

  public void ForgetSync()
  {
    using var tx = db.BeginTransaction();
    db.Execute("""
      DELETE FROM settings WHERE key GLOB 'sync:*';
      DROP TRIGGER IF EXISTS temp.sync_delete;
      DROP TRIGGER IF EXISTS temp.sync_refresh;
      """);
    tx.Commit();
  }

  /// <summary>调用方仅对本地新复制且通过同步策略的正文调用。超过传输限制的正文仍保存到本机。</summary>
  public ClipItem RecordSyncedText(string text, string source, long createdAt)
    => Record(ClipData.Text(text, source, createdAt), publish: true);

  public int QueueSyncHistory(Func<string, string, bool> allow)
  {
    if (allow == null) throw new ArgumentNullException(nameof(allow));
    using var tx = db.BeginTransaction();
    int count = EnqueueHistory(allow);
    tx.Commit();
    return count;
  }

  int EnqueueHistory(Func<string, string, bool> allow)
  {
    long start = SyncCounter(Outgoing);
    long sequence = start;
    var ids = new List<long>();
    // 两个置顶分支分别走已有的时间索引，再归并。用户的置顶顺序不参与时间排序。
    using (var cmd = db.Query("""
      SELECT id,created_at FROM clips WHERE pinned=0 AND kind<>2 AND created_at>0 AND byte_count<=@bytes
      UNION ALL
      SELECT id,created_at FROM clips WHERE pinned=1 AND kind<>2 AND created_at>0 AND byte_count<=@bytes
      ORDER BY created_at DESC,id DESC LIMIT @limit
      """, ("bytes", SyncBytes), ("limit", SyncLimit)))
    using (var rows = cmd.ExecuteReader())
      while (rows.Read()) ids.Add(rows.GetInt64(0));

    ids.Reverse();
    foreach (long id in ids)
    {
      var clip = Get(id);
      if (clip?.Text == null || !CanSend(clip) || !allow(clip.Text, clip.Source)) continue;
      sequence = checked(sequence + 1);
      Enqueue(id, -sequence);
    }
    if (sequence != start) SaveSequence(sequence);
    return checked((int)(sequence - start));
  }

  void Enqueue(long id, long signedSequence) =>
    db.Execute("INSERT OR REPLACE INTO settings SELECT " + QueueKey + ",@seq FROM clips WHERE id=@id",
      ("seq", signedSequence), ("id", id));

  void SaveSequence(long sequence)
  {
    if (sequence == long.MaxValue) throw new InvalidDataException("同步序号已用尽，请重新配对。");
    db.Execute("UPDATE settings SET value=@seq WHERE key=@key", ("key", Outgoing), ("seq", sequence));
    db.Execute("""
      DELETE FROM settings WHERE key IN (
        SELECT key FROM settings WHERE key GLOB 'sync:q:*'
        ORDER BY abs(CAST(value AS INTEGER)) DESC LIMIT -1 OFFSET @limit
      )
      """, ("limit", SyncLimit));
  }

  /// <summary>仅在发出前重读本机原文及来源。过滤掉的引用永久移除，避免将来放宽策略后意外补发。</summary>
  public IReadOnlyList<SyncText> ReadSync(long after, Func<string, string, bool> allow, long since = 0)
  {
    if (allow == null) throw new ArgumentNullException(nameof(allow));
    if (after < 0) throw new ArgumentOutOfRangeException(nameof(after));
    if (!SyncActive || SyncCounter(Outgoing) <= after) return Array.Empty<SyncText>();
    using var tx = db.BeginTransaction(deferred: true);
    var pending = new List<(long Id, long Signed, bool Expired)>();
    using (var cmd = db.Query($"""
      SELECT clips.id,CAST(settings.value AS INTEGER),clips.pinned=0 AND clips.created_at<@since
      FROM settings CROSS JOIN clips
      WHERE key GLOB 'sync:q:*' AND abs(CAST(value AS INTEGER))>@after
        AND clips.id=CAST(substr(key,8) AS INTEGER) AND key={QueueKey}
        AND clips.kind<>2 AND clips.byte_count<=@bytes
      ORDER BY abs(CAST(value AS INTEGER)) LIMIT @limit
      """, ("after", after), ("bytes", SyncBytes), ("limit", SyncLimit), ("since", since)))
    using (var rows = cmd.ExecuteReader())
      while (rows.Read()) pending.Add((rows.GetInt64(0), rows.GetInt64(1), rows.GetBoolean(2)));

    var result = new List<SyncText>(SyncBatch);
    foreach (var (id, signed, expired) in pending)
    {
      // 开机时清理可能还在分批进行。整队移除过期引用，不读取这些正文，也不删除本机原件。
      if (!expired && result.Count == SyncBatch) continue;
      var clip = expired ? null : Get(id);
      if (clip?.Text == null || !CanSend(clip) || !allow(clip.Text, clip.Source))
      {
        db.Execute("DELETE FROM settings WHERE key=(SELECT " + QueueKey + " FROM clips WHERE id=@id)", ("id", id));
        continue;
      }
      result.Add(new SyncText(Math.Abs(signed), clip.CreatedAt, clip.Text, signed < 0));
    }
    tx.Commit();
    return result;
  }

  /// <summary>同一事务中逐条校验并合并历史，最后推进游标。对方的内容不进本机发送队列。</summary>
  public int MergeSync(IReadOnlyList<SyncText> incoming, Func<string, string, bool> allow,
    long since = 0, long until = ClipData.MaxDate, Func<string, string, bool>? allowVerificationCode = null)
    => MergeSyncPage(incoming, allow, since, until, allowVerificationCode).Count;

  // 接续时仅可临时使用仍有效的超龄末条，不写回已过保留期的历史。
  internal bool HasPhoneRow(SyncText item)
  {
    byte[] digest = ClipData.Digest(ClipData.Text(item.Text, "手机", item.CreatedAt));
    return db.Value("SELECT 1 FROM clips WHERE digest=@hash AND created_at=@at AND source='手机' AND content=@body",
      ("hash", digest), ("at", item.CreatedAt), ("body", item.Text)) != null;
  }

  // 返回值只包含本次通过游标、去重和策略检查的项。不能根据整批变化数再从原始帧挑正文，
  // 否则一条通过就可能使同批的密钥、重播或未获授权的验证码被写入系统剪贴板。
  internal (int Count, SyncText? Latest, bool ClockAhead) MergeSyncPage(IReadOnlyList<SyncText> incoming,
    Func<string, string, bool> allow, long since = 0, long until = ClipData.MaxDate,
    Func<string, string, bool>? allowVerificationCode = null, long liveUntil = ClipData.MaxDate)
  {
    if (incoming == null) throw new ArgumentNullException(nameof(incoming));
    if (allow == null) throw new ArgumentNullException(nameof(allow));
    if (incoming.Count > SyncBatch) throw new ArgumentOutOfRangeException(nameof(incoming));
    if (!SyncActive) throw new InvalidOperationException("尚未配对。");
    if (incoming.Count == 0) return (0, null, false);
    using var tx = db.BeginTransaction();
    using var writer = new ClipWriter(db);
    long cursor = SyncCounter(Incoming), previous = 0;
    int changed = 0;
    bool clockAhead = false;
    SyncText? latest = null;
    foreach (var entry in incoming)
    {
      if (entry == null || entry.Sequence <= previous || entry.Sequence == long.MaxValue)
        throw new InvalidDataException("同步记录顺序无效。");
      previous = entry.Sequence;
      ClipData.Validate(entry.Text, SyncBytes);
      var item = ClipData.Text(entry.Text, "手机", entry.CreatedAt);
      if (!CanSend(item)) throw new InvalidDataException("同步记录格式无效。");
      var accept = entry.VerificationCode ? allowVerificationCode : allow;
      bool transient = item.CreatedAt < since;
      if (entry.Sequence <= cursor || item.CreatedAt > until ||
        (transient && (!entry.Startup || entry.Historical || entry.Reconnect || entry.VerificationCode)) ||
        accept == null || !accept(entry.Text, item.Source)) continue;
      byte[] hash = ClipData.Digest(item);
      var old = db.Value("SELECT created_at FROM clips WHERE digest=@hash AND kind=@kind",
        ("hash", hash), ("kind", (int)item.Kind));
      // 即使本机时间更新，仍须让写入器复核实际摘要与原文，不能凭陈旧索引确认收妥。
      if (!transient) writer.Save(item, hash, true);
      if (old is long time && time >= item.CreatedAt) continue;
      if (!transient) changed++;
      if (!entry.Historical && entry.CreatedAt > liveUntil) clockAhead = true;
      if (!entry.Historical && entry.CreatedAt <= liveUntil &&
          (latest == null || entry.CreatedAt >= latest.CreatedAt)) latest = entry;
    }
    if (previous > cursor)
      db.Execute("UPDATE settings SET value=@seq WHERE key=@key", ("key", Incoming), ("seq", previous));
    tx.Commit();
    return (changed, latest, clockAhead);
  }
}
