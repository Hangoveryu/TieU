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
  SqliteCommand? repair;

  internal bool Save(ClipItem item, byte[] hash, bool merge)
  {
    // 重复项不消耗自增 ID。导入/撤销时尽可能沿用旧 ID，冲突时由目标库分配。
    // 旧版 JS 安全整数之外的外来编号重新分配，避免外来 ID 耗尽本机自增序列。
    long? preferredId = item.Id is > 0 and <= 9_007_199_254_740_991 ? item.Id : null;
    var add = Bind(ref insert, """
      INSERT INTO clips(id,kind,content,digest,source,created_at,pinned,width,height,byte_count)
      SELECT CASE WHEN EXISTS(SELECT 1 FROM clips WHERE id=@id) THEN NULL ELSE @id END,
        @kind,@content,@hash,@source,@time,@pin,@w,@h,@bytes
      WHERE NOT EXISTS(SELECT 1 FROM clips WHERE digest=@hash)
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

    // 只有类型、摘要、尺寸和字节数一致，才能用刚采集的原件纠正损坏的正文或附件。
    // 导入和撤销只合并元数据，不能借由相同摘要替换有冲突的本机原件。
    // quick_check 不比较索引与主表。先按索引取候选 ID，再经主键核对表内摘要。
    var update = Bind(ref refresh, """
      UPDATE clips NOT INDEXED SET
        content=CASE WHEN @merge THEN content ELSE @content END,
        created_at=CASE WHEN @merge AND created_at>=@time THEN created_at ELSE @time END,
        source=CASE WHEN @merge AND created_at>=@time THEN source ELSE @source END,
        pinned=max(pinned,@pin)
      WHERE id=(SELECT id FROM clips WHERE digest=@hash AND kind=@kind)
        AND digest=@hash AND kind=@kind AND width=@w AND height=@h AND byte_count=@bytes
        AND NOT EXISTS(SELECT 1 FROM clips WHERE digest=@hash AND kind<>@kind)
        AND (@kind=2 OR NOT EXISTS(SELECT 1 FROM image_data WHERE clip_id=clips.id))
        AND (NOT @merge OR content IS @content)
      RETURNING id,pinned
      """, ("time", item.CreatedAt), ("source", item.Source), ("pin", item.Pinned),
      ("hash", hash), ("kind", (int)item.Kind), ("merge", merge), ("content", item.Text),
      ("w", item.Width), ("h", item.Height), ("bytes", item.ByteCount));
    using (var reader = update.ExecuteReader())
    {
      if (!reader.Read()) throw new InvalidDataException("重复记录与现有数据不符。");
      item.Id = reader.GetInt64(0);
      item.Pinned = reader.GetBoolean(1);
    }
    if (item.Kind == ClipKind.Image)
    {
      if (merge)
      {
        // 必须存在字节完全一致的本机原图。只更新有差异的可再生预览。
        if (db.Value("SELECT thumb=@thumb FROM image_data WHERE clip_id=@id AND png=@png",
          ("id", item.Id), ("png", item.Png), ("thumb", item.Thumbnail)) is not long same)
          throw new InvalidDataException("重复图片与已有原图不符。");
        if (same == 0)
          db.Execute("UPDATE image_data SET thumb=@thumb WHERE clip_id=@id", ("thumb", item.Thumbnail), ("id", item.Id));
      }
      else
      {
        ClipData.CheckStoredThumbnail(item.Thumbnail!);
        // 健康的重复截图不再写入大块 PNG，缺失或损坏的附件在同一事务内补齐。
        Bind(ref repair, """
          INSERT INTO image_data(clip_id,thumb,png) VALUES(@id,@thumb,@png)
          ON CONFLICT(clip_id) DO UPDATE SET thumb=excluded.thumb,png=excluded.png
          WHERE image_data.png<>excluded.png OR image_data.thumb<>excluded.thumb
          """, ("id", item.Id), ("thumb", item.Thumbnail), ("png", item.Png)).ExecuteNonQuery();
      }
    }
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
    repair?.Dispose();
  }
}
