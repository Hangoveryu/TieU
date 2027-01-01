using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace TieU.Storage;

/// <summary>一条私有连接。调用方在同一后台队列中串行执行所有操作。</summary>
public sealed partial class ClipStore : IDisposable
{
  readonly string path;
  readonly SqliteConnection db;
  readonly Func<byte[], ImagePayload>? rebuildImage;
  object clearOwner = new();

  public ClipStore(string absoluteDatabasePath) : this(absoluteDatabasePath, null) { }

  /// <summary>仅在备份或撤销所需的缩略图损坏时，才用调用方的受限解码器重建。</summary>
  public ClipStore(string absoluteDatabasePath, Func<byte[], ImagePayload>? rebuildImage)
  {
    this.rebuildImage = rebuildImage;
    path = StoreFiles.LocalPath(absoluteDatabasePath);
    db = Database.Open(path);
  }

  public ClipItem RecordText(string text, string source, long createdAt)
    => Record(ClipData.Text(text, source, createdAt));

  public ClipItem RecordImage(ImagePayload image, string source, long createdAt)
    => Record(ClipData.Image(image, source, createdAt));

  ClipItem Record(ClipItem item, bool publish = false)
  {
    byte[] hash = ClipData.Digest(item);
    using var tx = db.BeginTransaction();
    using var writer = new ClipWriter(db);
    if (!writer.Save(item, hash, false))
      item.Note = ReadNote(db.Value("SELECT " + NoteSql + " FROM clips WHERE id=@id", ("id", item.Id)));
    if (publish && CanSend(item) && SyncActive)
    {
      long sequence = checked(SyncCounter(Outgoing) + 1);
      Enqueue(item.Id, sequence);
      SaveSequence(sequence);
    }
    tx.Commit();
    item.Png = null;
    item.Thumbnail = null;
    return item;
  }

  public bool TogglePin(long id)
  {
    using var tx = db.BeginTransaction();
    object? result = db.Value("UPDATE clips SET pinned=1-pinned WHERE id=@id RETURNING pinned", ("id", id));
    if (result == null) throw new KeyNotFoundException("记录已不存在。");
    db.Execute("DELETE FROM settings WHERE key=@key", ("key", PinKey(id)));
    tx.Commit();
    return Convert.ToBoolean(result);
  }

  public int CountPinned() => checked((int)db.Number("SELECT count(*) FROM clips WHERE pinned=1"));

  public IReadOnlyList<ClipItem> Delete(IReadOnlyList<long> ids)
  {
    if (ids == null) throw new ArgumentNullException(nameof(ids));
    var removed = new List<ClipItem>();
    using var tx = db.BeginTransaction();
    foreach (long id in ids.Distinct())
    {
      var item = ReadById(id, true);
      if (item == null) continue;
      if (item.Pinned)
      {
        item.UndoPinRank = PinRank(db, id);
        db.Execute("DELETE FROM settings WHERE key=@key", ("key", PinKey(id)));
      }
      db.Execute("DELETE FROM clips WHERE id=@id", ("id", id));
      removed.Add(item);
    }
    tx.Commit();
    return removed;
  }

  /// <summary>仅接收 Delete 返回的完整快照，避免将列表片段误作全文写回。</summary>
  public int RestoreDeleted(IReadOnlyList<ClipItem> items)
  {
    if (items == null) throw new ArgumentNullException(nameof(items));
    using var tx = db.BeginTransaction();
    using var writer = new ClipWriter(db);
    int added = 0;
    foreach (var old in items)
    {
      if (old?.UndoDigest == null) throw new ArgumentException("缺少可撤销的记录。", nameof(items));
      var item = old.Kind == ClipKind.Image
        ? ClipData.Image(new ImagePayload(old.Png!, old.Thumbnail!, old.Width, old.Height), old.Source, old.CreatedAt)
        : ClipData.Text(old.Text!, old.Source, old.CreatedAt);
      item.Pinned = old.Pinned;
      item.Id = old.Id;
      if (!ClipData.Digest(item).SequenceEqual(old.UndoDigest)) throw BadDigest();
      bool inserted = writer.Save(item, old.UndoDigest, true);
      if (inserted) added++;
      // 删除后又复制了同一内容时可能合并到新 ID，已重新排序的以新顺序为准。
      if (old.UndoPinRank > 0 && (inserted || PinRank(db, item.Id) == 0))
        SetPinRank(item.Id, old.UndoPinRank);
      MergeNote(item.Id, old.Note);
    }
    tx.Commit();
    return added;
  }

  public int ClearUnpinned() => db.Execute("DELETE FROM clips WHERE pinned=0");

  // 两项必须始终在同一连接上比较，分别覆盖本连接写入和其他连接的提交。
  (long Changes, long Version) VersionStamp() =>
    (db.Number("SELECT total_changes()"), db.Number("PRAGMA data_version"));

  public ClearPlan PlanClearUnpinned()
  {
    // 只在读取快照时取锁。用户停留在确认框内时，其他记录仍可正常写入。
    using var tx = db.BeginTransaction(deferred: false);
    var version = VersionStamp();
    var plan = new ClearPlan(checked((int)db.Number("SELECT count(*) FROM clips WHERE pinned=0")),
      clearOwner, version.Changes, version.Version);
    tx.Commit();
    return plan;
  }

  public int ClearUnpinned(ClearPlan plan)
  {
    if (plan == null) throw new ArgumentNullException(nameof(plan));
    // total_changes 覆盖本连接，data_version 覆盖其他连接。先取得写锁以消除检查到删除的空窗。
    using var tx = db.BeginTransaction(deferred: false);
    if (!ReferenceEquals(plan.Owner, clearOwner) || (plan.Changes, plan.Version) != VersionStamp())
      throw new InvalidOperationException("历史已变化，请重新确认清空范围。");
    int removed = ClearUnpinned();
    if (removed != plan.Count) throw new InvalidOperationException("清空数量发生变化，请重新确认。");
    tx.Commit();
    clearOwner = new();
    return removed;
  }

  public int CountExpired(long cutoff) => checked((int)db.Number(
    "SELECT count(*) FROM clips WHERE pinned=0 AND created_at<@cutoff", ("cutoff", cutoff)));

  /// <summary>按最旧顺序删除一批，最多 500 条。字节预算可能先于行数用尽，持续清理时以返回 0 为结束。</summary>
  public int Expire(long cutoff, int limit = 500)
  {
    if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
    // secure_delete 会把置零页写入 WAL。按原件大小计费，图片预留最大缩略图空间，
    // 不读取正文或图片。单项超过预算时仍删除最旧一项，避免其阻塞后续所有清理。
    return db.Execute("""
      DELETE FROM clips WHERE id IN (
        WITH oldest AS (
          SELECT id, created_at, byte_count + CASE WHEN kind=2 THEN @thumb ELSE 0 END AS bytes
          FROM clips WHERE pinned=0 AND created_at<@cutoff ORDER BY created_at,id LIMIT @limit
        ), totals AS (
          SELECT id, bytes, sum(bytes) OVER (ORDER BY created_at,id ROWS UNBOUNDED PRECEDING) AS used
          FROM oldest
        )
        SELECT id FROM totals WHERE used<=@budget OR used=bytes
      )
      """, ("cutoff", cutoff), ("limit", Math.Min(limit, 500)),
      ("thumb", ClipData.MaxThumb), ("budget", 4 * 1024 * 1024));
  }

  public void Maintain()
  {
    // 每次空闲维护最多处理 1 MiB 空页，避免一次整理整库占满工作队列。
    if (db.Number("PRAGMA freelist_count") > 0) db.Execute("PRAGMA incremental_vacuum(256)");
    db.Execute("PRAGMA wal_checkpoint(TRUNCATE); PRAGMA shrink_memory");
  }

  public string? GetSetting(string key)
  {
    ClipData.Validate(key, 128);
    var value = db.Value("SELECT CAST(value AS BLOB) FROM settings WHERE key=@key", ("key", key));
    return value == null ? null : ClipData.StoredSetting((byte[])value);
  }

  public void SetSetting(string key, string value)
  {
    ClipData.Validate(key, 128);
    ClipData.Validate(value, 4096, true);
    if (key.StartsWith("note:", StringComparison.Ordinal) || key.StartsWith("sync:", StringComparison.Ordinal)
      || !ValidSetting(key, value))
      throw new ArgumentException("设置值不受支持。", nameof(value));
    db.Execute("INSERT INTO settings(key,value) VALUES(@key,@value) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
      ("key", key), ("value", value));
  }

  internal static bool IsThemePreset(string value) =>
    value is "sky" or "ink" or "wheat" or "pine" or "polar" or "peach";

  internal static bool IsRetentionDays(string value) =>
    value is "1" or "3" or "5" or "7" or "15" or "30";

  static bool ValidSetting(string key, string value) => key switch
  {
    "theme" => value is "system" or "dark" or "light",
    "theme_preset" => IsThemePreset(value),
    "retention_days" => IsRetentionDays(value),
    _ => true
  };

  public void Dispose() => db.Dispose();
}
