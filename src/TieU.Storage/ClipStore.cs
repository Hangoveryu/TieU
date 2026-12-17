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
  object clearOwner = new();

  public ClipStore(string absoluteDatabasePath)
  {
    path = StoreFiles.LocalPath(absoluteDatabasePath);
    db = Database.Open(path);
  }

  public ClipItem RecordText(string text, string source, long createdAt)
    => Record(ClipData.Text(text, source, createdAt));

  public ClipItem RecordImage(ImagePayload image, string source, long createdAt)
    => Record(ClipData.Image(image, source, createdAt));

  ClipItem Record(ClipItem item)
  {
    byte[] hash = ClipData.Digest(item);
    using var tx = db.BeginTransaction();
    using var writer = new ClipWriter(db);
    writer.Save(item, hash, false);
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
    tx.Commit();
    return Convert.ToBoolean(result);
  }

  public IReadOnlyList<ClipItem> Delete(IReadOnlyList<long> ids)
  {
    if (ids == null) throw new ArgumentNullException(nameof(ids));
    var removed = new List<ClipItem>();
    using var tx = db.BeginTransaction();
    foreach (long id in ids.Distinct())
    {
      var item = ReadById(id, true);
      if (item == null) continue;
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
      if (writer.Save(item, old.UndoDigest, true)) added++;
    }
    tx.Commit();
    return added;
  }

  public int ClearUnpinned() => db.Execute("DELETE FROM clips WHERE pinned=0");

  public ClearPlan PlanClearUnpinned()
  {
    // 只在读取快照时取锁。用户停留在确认框内时，其他记录仍可正常写入。
    using var tx = db.BeginTransaction(deferred: false);
    var plan = new ClearPlan(checked((int)db.Number("SELECT count(*) FROM clips WHERE pinned=0")),
      clearOwner, db.Number("SELECT total_changes()"), db.Number("PRAGMA data_version"));
    tx.Commit();
    return plan;
  }

  public int ClearUnpinned(ClearPlan plan)
  {
    if (plan == null) throw new ArgumentNullException(nameof(plan));
    // total_changes 覆盖本连接，data_version 覆盖其他连接。先取得写锁以消除检查到删除的空窗。
    using var tx = db.BeginTransaction(deferred: false);
    if (!ReferenceEquals(plan.Owner, clearOwner) || plan.Changes != db.Number("SELECT total_changes()")
      || plan.Version != db.Number("PRAGMA data_version"))
      throw new InvalidOperationException("历史已变化，请重新确认清空范围。");
    int removed = ClearUnpinned();
    if (removed != plan.Count) throw new InvalidOperationException("清空数量发生变化，请重新确认。");
    tx.Commit();
    clearOwner = new();
    return removed;
  }

  public int CountExpired(long cutoff) => checked((int)db.Number(
    "SELECT count(*) FROM clips WHERE pinned=0 AND created_at<@cutoff", ("cutoff", cutoff)));

  public int Expire(long cutoff, int limit = 500)
  {
    if (limit < 1) throw new ArgumentOutOfRangeException(nameof(limit));
    return db.Execute("""
      DELETE FROM clips WHERE id IN (
        SELECT id FROM clips WHERE pinned=0 AND created_at<@cutoff ORDER BY created_at,id LIMIT @limit
      )
      """, ("cutoff", cutoff), ("limit", limit));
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
    return db.String("SELECT value FROM settings WHERE key=@key", ("key", key));
  }

  public void SetSetting(string key, string value)
  {
    ClipData.Validate(key, 128);
    ClipData.Validate(value, 4096, true);
    if (!ValidSetting(key, value)) throw new ArgumentException("设置值不受支持。", nameof(value));
    db.Execute("INSERT INTO settings(key,value) VALUES(@key,@value) ON CONFLICT(key) DO UPDATE SET value=excluded.value",
      ("key", key), ("value", value));
  }

  static bool ValidSetting(string key, string value) => key switch
  {
    "theme" => value is "system" or "dark" or "light",
    "retention_days" => value is "1" or "3" or "5",
    _ => true
  };

  public void Dispose() => db.Dispose();
}
