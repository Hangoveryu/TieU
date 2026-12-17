using System;
using System.IO;
using Microsoft.Data.Sqlite;

namespace TieU.Storage;

// 生命周期限于一个写事务。迁移多条记录时复用同一批语句，避免逐行解析 SQL。
internal sealed class ClipWriter(SqliteConnection db) : IDisposable
{
  SqliteCommand? insert;
  SqliteCommand? refresh;
  SqliteCommand? image;

  internal bool Save(ClipItem item, byte[] hash, bool merge)
  {
    // 重复项不消耗自增 ID。导入/撤销时尽可能沿用旧 ID，冲突时由目标库分配。
    // 旧版 JS 安全整数之外的外来编号重新分配，避免外来 ID 耗尽本机自增序列。
    long? preferredId = item.Id is > 0 and <= 9_007_199_254_740_991 ? item.Id : null;
    var add = Bind(ref insert, """
      INSERT INTO clips(id,kind,content,digest,source,created_at,pinned,width,height,byte_count)
      SELECT CASE WHEN EXISTS(SELECT 1 FROM clips WHERE id=@id) THEN NULL ELSE @id END,
        @kind,@content,@hash,@source,@time,@pin,@w,@h,@bytes
      WHERE NOT EXISTS(SELECT 1 FROM clips WHERE digest=@hash AND kind=@kind)
      RETURNING id
      """, ("id", preferredId), ("kind", (int)item.Kind), ("content", item.Text),
      ("hash", hash), ("source", item.Source), ("time", item.CreatedAt), ("pin", item.Pinned),
      ("w", item.Width), ("h", item.Height), ("bytes", item.ByteCount));
    if (add.ExecuteScalar() is long id)
    {
      item.Id = id;
      if (item.Kind == ClipKind.Image)
        Bind(ref image, "INSERT INTO image_data(clip_id,thumb,png) VALUES(@id,@thumb,@png)",
          ("id", id), ("thumb", item.Thumbnail), ("png", item.Png)).ExecuteNonQuery();
      return true;
    }

    // 本机复制刷新来源。合并保留较新一条的时间和来源，置顶状态取并集。
    var update = Bind(ref refresh, """
      UPDATE clips SET
        created_at=CASE WHEN @merge AND created_at>=@time THEN created_at ELSE @time END,
        source=CASE WHEN @merge AND created_at>=@time THEN source ELSE @source END,
        pinned=max(pinned,@pin)
      WHERE digest=@hash AND kind=@kind RETURNING id,pinned
      """, ("time", item.CreatedAt), ("source", item.Source), ("pin", item.Pinned),
      ("hash", hash), ("kind", (int)item.Kind), ("merge", merge));
    using var reader = update.ExecuteReader();
    if (!reader.Read()) throw new InvalidDataException("无法刷新重复记录。");
    item.Id = reader.GetInt64(0);
    item.Pinned = reader.GetBoolean(1);
    return false;
  }

  SqliteCommand Bind(ref SqliteCommand? command, string sql, params (string key, object? value)[] args)
  {
    if (command == null) return command = db.Query(sql, args);
    for (int i = 0; i < args.Length; i++)
      command.Parameters[i].Value = args[i].value ?? DBNull.Value;
    return command;
  }

  public void Dispose()
  {
    insert?.Dispose();
    refresh?.Dispose();
    image?.Dispose();
  }
}
