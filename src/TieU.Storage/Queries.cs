using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace TieU.Storage;

public sealed partial class ClipStore
{
  const string Columns = "id,kind,created_at,pinned,source,width,height,byte_count,";

  public IReadOnlyList<ClipItem> Find(ClipQuery query, int limit = 80, ClipItem? after = null)
    => Fetch(query, limit, after, 0);

  public IReadOnlyList<ClipItem> FindAt(ClipQuery query, int offset, int limit = 80)
    => Fetch(query, limit, null, offset);

  IReadOnlyList<ClipItem> Fetch(ClipQuery query, int limit, ClipItem? after, int offset)
  {
    if (limit < 1 || limit > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
    if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
    using var cmd = Filtered(query, after, limit, offset);
    using var reader = cmd.ExecuteReader();
    var result = new List<ClipItem>();
    while (reader.Read()) result.Add(ReadItem(reader));
    return result;
  }

  public int Count(ClipQuery query)
  {
    using var cmd = Filtered(query, null, null);
    return Convert.ToInt32(cmd.ExecuteScalar());
  }

  // An open panel must keep its original order while new copies arrive. Keep only 8 bytes
  // per ID, not an open read transaction that would prevent WAL checkpoints for pinned panels.
  public long[] ReadOrder(ClipQuery query)
  {
    using var cmd = Filtered(query, null, null, orderOnly: true);
    using var reader = cmd.ExecuteReader();
    var ids = new List<long>();
    while (reader.Read()) ids.Add(reader.GetInt64(0));
    return ids.ToArray();
  }

  public IReadOnlyList<ClipItem?> ReadPage(long[] order, int start, int limit, string term)
  {
    if (order == null) throw new ArgumentNullException(nameof(order));
    if (start < 0 || start > order.Length) throw new ArgumentOutOfRangeException(nameof(start));
    if (limit < 1 || limit > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
    int size = Math.Min(order.Length - start, limit);
    if (size == 0) return Array.Empty<ClipItem?>();
    var args = new List<(string key, object? value)>();
    string snippet = Snippet(term, args);
    string ids = string.Join(",", Enumerable.Range(0, size).Select(i => "@id" + i));
    for (int i = 0; i < size; ++i) args.Add(("id" + i, order[start + i]));
    using var cmd = db.Query("SELECT " + Columns + snippet + " FROM clips WHERE id IN (" + ids + ")", args.ToArray());
    using var reader = cmd.ExecuteReader();
    var rows = new Dictionary<long, ClipItem>();
    while (reader.Read())
    {
      var item = ReadItem(reader);
      rows.Add(item.Id, item);
    }
    var result = new ClipItem?[size];
    for (int i = 0; i < size; ++i)
      if (rows.TryGetValue(order[start + i], out var item)) result[i] = item;
    return result;
  }

  static string Snippet(string term, List<(string key, object? value)> args)
  {
    if (string.IsNullOrEmpty(term)) return "substr(content,1,320)";
    ClipData.Validate(term, ClipData.MaxText);
    args.Add(("needle", term));
    // Show context around deep hits even when several documents share the same prefix.
    // lower() and LIKE both case-fold ASCII in the bundled SQLite build.
    return """
      CASE WHEN byte_count <= 320 OR instr(lower(substr(content,1,320)),lower(@needle))>0
        THEN substr(content,1,320)
        ELSE '…'||substr(content,max(1,instr(lower(content),lower(@needle))-12),319)
      END
      """;
  }

  SqliteCommand Filtered(ClipQuery query, ClipItem? after, int? limit, int offset = 0, bool orderOnly = false)
  {
    if (query == null) throw new ArgumentNullException(nameof(query));
    var predicates = new List<string>();
    var args = new List<(string key, object? value)>();
    switch (query.Filter)
    {
      case ClipFilter.All: break;
      case ClipFilter.Text: predicates.Add("kind=0"); break;
      case ClipFilter.Link: predicates.Add("kind=1"); break;
      case ClipFilter.Image: predicates.Add("kind=2"); break;
      case ClipFilter.Pinned: predicates.Add("pinned=1"); break;
      default: throw new ArgumentOutOfRangeException(nameof(query.Filter));
    }
    if (!string.IsNullOrEmpty(query.Text))
    {
      ClipData.Validate(query.Text, ClipData.MaxText);
      string escaped = query.Text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
      // 超长搜索不交给有模式长度上限的 LIKE。SQLite 内置 lower 与 LIKE 一样只折叠 ASCII。
      if (ClipData.Utf8.GetByteCount(escaped) <= 49000)
      {
        predicates.Add("content LIKE @pattern ESCAPE '\\'");
        args.Add(("pattern", "%" + escaped + "%"));
      }
      else
      {
        predicates.Add("instr(lower(content),lower(@pattern))>0");
        args.Add(("pattern", query.Text));
      }
    }
    if (!string.IsNullOrEmpty(query.Source))
    {
      ClipData.Validate(query.Source, 160);
      predicates.Add("source=@source COLLATE NOCASE");
      args.Add(("source", query.Source));
    }
    if (query.Since > 0)
    {
      predicates.Add("created_at>=@since");
      args.Add(("since", query.Since));
    }
    if (after != null)
    {
      predicates.Add("(pinned,created_at,id)<(@pin,@time,@id)");
      args.Add(("pin", after.Pinned));
      args.Add(("time", after.CreatedAt));
      args.Add(("id", after.Id));
    }
    string sql = limit.HasValue
      ? "SELECT " + Columns + Snippet(query.Text, args) + " FROM clips"
      : orderOnly ? "SELECT id FROM clips" : "SELECT count(*) FROM clips";
    if (predicates.Count != 0) sql += " WHERE " + string.Join(" AND ", predicates);
    if (limit.HasValue || orderOnly) sql += " ORDER BY pinned DESC,created_at DESC,id DESC";
    if (limit.HasValue)
    {
      sql += " LIMIT @limit";
      args.Add(("limit", limit.Value));
      if (offset > 0)
      {
        sql += " OFFSET @offset";
        args.Add(("offset", offset));
      }
    }
    return db.Query(sql, args.ToArray());
  }

  public ClipItem? Get(long id) => ReadById(id, false);

  ClipItem? ReadById(long id, bool forUndo)
  {
    using var cmd = db.Query("SELECT " + Columns + "content,png,digest" + (forUndo ? ",thumb" : "") +
      " FROM clips LEFT JOIN image_data ON clip_id=id WHERE id=@id", ("id", id));
    using var reader = cmd.ExecuteReader();
    if (!reader.Read()) return null;
    var item = ReadItem(reader);
    if (item.Kind == ClipKind.Image)
    {
      if (reader.IsDBNull(9)) throw new InvalidDataException("图片附件缺失。");
      item.Png = (byte[])reader.GetValue(9);
      ClipData.CheckPng(item.Png, false, item.Width, item.Height);
      if (forUndo)
      {
        item.Thumbnail = (byte[])reader.GetValue(11);
        ClipData.CheckPng(item.Thumbnail, true);
      }
    }
    else
    {
      if (!reader.IsDBNull(9)) throw new InvalidDataException("记录类型和附件不符。");
      ClipData.Validate(item.Text!, ClipData.MaxText);
    }
    byte[] digest = (byte[])reader.GetValue(10);
    if (item.ByteCount != (item.Png?.Length ?? ClipData.Utf8.GetByteCount(item.Text!))
      || !ClipData.Digest(item).SequenceEqual(digest)) throw BadDigest();
    if (forUndo) item.UndoDigest = digest;
    return item;
  }

  static ClipItem ReadItem(SqliteDataReader reader) => new()
  {
    Id = reader.GetInt64(0),
    Kind = (ClipKind)reader.GetInt32(1),
    CreatedAt = reader.GetInt64(2),
    Pinned = reader.GetBoolean(3),
    Source = reader.GetString(4),
    Width = reader.GetInt32(5),
    Height = reader.GetInt32(6),
    ByteCount = reader.GetInt64(7),
    Text = reader.IsDBNull(8) ? null : reader.GetString(8)
  };

  public byte[]? GetThumbnail(long id)
  {
    var thumb = db.Value("SELECT thumb FROM image_data WHERE clip_id=@id", ("id", id)) as byte[];
    if (thumb != null) ClipData.CheckPng(thumb, true);
    return thumb;
  }

  public IReadOnlyList<string> GetSources()
  {
    var result = new List<string>();
    using var cmd = db.Query("SELECT DISTINCT source COLLATE NOCASE FROM clips WHERE source<>'' ORDER BY source COLLATE NOCASE");
    using var reader = cmd.ExecuteReader();
    while (reader.Read()) result.Add(reader.GetString(0));
    return result;
  }
}
