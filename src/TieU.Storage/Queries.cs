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
    return Ordered<ClipItem>(query, after, limit, offset, ReadItem);
  }

  List<T> Ordered<T>(ClipQuery query, ClipItem? after, int? limit, int offset, Func<SqliteDataReader, T> read)
  {
    if (query == null) throw new ArgumentNullException(nameof(query));
    var result = new List<T>();
    void Append(bool? pins)
    {
      using var cmd = Filtered(query, after, limit - result.Count, offset, orderOnly: !limit.HasValue, pins: pins);
      using var reader = cmd.ExecuteReader();
      while (reader.Read()) result.Add(read(reader));
    }

    // 自定义排序仅覆盖置顶组。普通历史继续顺序遍历 clip_order，避免为了数个置顶项重排十万行。
    if (!query.HidePinned && after?.Pinned != false && HasPinOrder())
    {
      Append(true);
      if (query.Filter == ClipFilter.Pinned || result.Count == limit) return result;
      if (offset > 0 && result.Count == 0)
      {
        using var count = Filtered(query, null, null, pins: true);
        offset -= Convert.ToInt32(count.ExecuteScalar());
      }
      else offset = 0;
      Append(false);
    }
    else Append(null);
    return result;
  }

  public int Count(ClipQuery query)
  {
    using var cmd = Filtered(query, null, null);
    return Convert.ToInt32(cmd.ExecuteScalar());
  }

  // An open panel must keep its original order while new copies arrive. Keep only 8 bytes
  // per ID, not an open read transaction that would prevent WAL checkpoints for pinned panels.
  public long[] ReadOrder(ClipQuery query) =>
    Ordered(query, null, null, 0, reader => reader.GetInt64(0)).ToArray();

  // 只在当前连接上复用无条件查询的 ID。正文和第一屏摘要每次重读。
  private IReadOnlyList<long>? panelOrder;
  private bool panelHidePinned;
  private (long Changes, long Version) panelVersion;

  internal (IReadOnlyList<ClipItem> first, IReadOnlyList<long> order) ReadPanel(ClipQuery query, int pageSize)
  {
    if (pageSize < 1 || pageSize >= 1000) throw new ArgumentOutOfRangeException(nameof(pageSize));
    // 两次 SELECT 必须属于同一快照。在返回给面板前结束事务，不长期持有 WAL 读锁。
    using var read = db.BeginTransaction(deferred: true);
    var first = Find(query, pageSize + 1);
    bool all = query.Filter == ClipFilter.All && string.IsNullOrEmpty(query.Text) &&
      string.IsNullOrEmpty(query.Source) && query.Since == 0;
    var version = all && first.Count > pageSize ? VersionStamp() : default;
    IReadOnlyList<long> order;
    if (first.Count <= pageSize) order = Array.AsReadOnly(first.Select(row => row.Id).ToArray());
    else if (all && panelOrder != null && panelVersion == version && panelHidePinned == query.HidePinned &&
        first.Select(row => row.Id).SequenceEqual(panelOrder.Take(first.Count)))
      order = panelOrder;
    else order = Array.AsReadOnly(ReadOrder(query));
    read.Commit();
    if (all)
    {
      // 小库重读很快，大库最多保留 1 MiB 的 ID。已有面板引用的只读数组不原地修改。
      panelOrder = order.Count is >= 8192 and <= 131072 ? order : null;
      panelHidePinned = query.HidePinned;
      panelVersion = version;
    }
    return (first, order);
  }

  public IReadOnlyList<ClipItem?> ReadPage(long[] order, int start, int limit, string term) =>
    ReadPage((IReadOnlyList<long>)order, start, limit, term);

  internal IReadOnlyList<ClipItem?> ReadPage(IReadOnlyList<long> order, int start, int limit, string term)
  {
    if (order == null) throw new ArgumentNullException(nameof(order));
    if (start < 0 || start > order.Count) throw new ArgumentOutOfRangeException(nameof(start));
    if (limit < 1 || limit > 1000) throw new ArgumentOutOfRangeException(nameof(limit));
    int size = Math.Min(order.Count - start, limit);
    if (size == 0) return Array.Empty<ClipItem?>();
    var args = new List<(string key, object? value)>();
    string snippet = Snippet(term, args);
    string ids = string.Join(",", Enumerable.Range(0, size).Select(i => "@id" + i));
    for (int i = 0; i < size; ++i) args.Add(("id" + i, order[start + i]));
    using var cmd = db.Query("SELECT " + Columns + snippet + "," + NoteSql +
      " FROM clips WHERE id IN (" + ids + ")", args.ToArray());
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

  SqliteCommand Filtered(ClipQuery query, ClipItem? after, int? limit, int offset = 0,
    bool orderOnly = false, bool? pins = null)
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
    if (query.HidePinned) predicates.Add("pinned=0");
    if (!string.IsNullOrEmpty(query.Text))
    {
      ClipData.Validate(query.Text, ClipData.MaxText);
      string escaped = query.Text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
      // 超长搜索不交给有模式长度上限的 LIKE。SQLite 内置 lower 与 LIKE 一样只折叠 ASCII。
      if (ClipData.Utf8.GetByteCount(escaped) <= 49000)
      {
        const string matchContent = "content LIKE @pattern ESCAPE '\\'";
        predicates.Add(query.Text.Length <= MaxNoteLength && HasNotes()
          ? "(" + matchContent + " OR id IN (" + MatchingNotes + "))" : matchContent);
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
    if (pins.HasValue) predicates.Add(pins.Value ? "pinned=1" : "pinned=0");
    if (after != null && pins == true)
    {
      predicates.Add("(" + RankSql + ",-created_at,-id)>(@rank,-@time,-@id)");
      args.Add(("rank", after.CursorPinRank ?? PinRank(db, after.Id)));
      args.Add(("time", after.CreatedAt));
      args.Add(("id", after.Id));
    }
    else if (after != null && pins == null)
    {
      predicates.Add("(pinned,created_at,id)<(@pin,@time,@id)");
      args.Add(("pin", after.Pinned));
      args.Add(("time", after.CreatedAt));
      args.Add(("id", after.Id));
    }
    string sql = limit.HasValue
      ? "SELECT " + Columns + Snippet(query.Text, args) + "," + NoteSql +
        (pins == true ? "," + RankSql + " AS pin_rank" : "") + " FROM clips"
      : orderOnly ? "SELECT id FROM clips" : "SELECT count(*) FROM clips";
    if (predicates.Count != 0) sql += " WHERE " + string.Join(" AND ", predicates);
    if (limit.HasValue || orderOnly)
      sql += pins == true ? " ORDER BY " + (limit.HasValue ? "pin_rank" : RankSql) + ",created_at DESC,id DESC"
        : " ORDER BY pinned DESC,created_at DESC,id DESC";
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

  ClipItem? ReadById(long id, bool forUndo, SqliteConnection? from = null)
  {
    // 完整读取要校验数据库原始字节。GetString 可能把损坏的 UTF-8 替换成合法的 U+FFFD。
    using var cmd = (from ?? db).Query("SELECT id,kind,created_at,pinned,CAST(source AS BLOB),width,height,byte_count," +
      "CAST(content AS BLOB),png,digest" + (forUndo ? ",thumb," : ",") + NoteSql +
      " FROM clips LEFT JOIN image_data ON clip_id=id WHERE id=@id", ("id", id));
    using var reader = cmd.ExecuteReader();
    if (!reader.Read()) return null;
    byte[]? text = reader.IsDBNull(8) ? null : (byte[])reader.GetValue(8);
    var item = ReadItem(reader, Decode((byte[])reader.GetValue(4)), text == null ? null : Decode(text));
    item.Note = ReadNote(reader.GetValue(reader.FieldCount - 1));
    if (item.Kind == ClipKind.Image)
    {
      if (reader.IsDBNull(9)) throw new InvalidDataException("图片附件缺失。");
      item.Png = (byte[])reader.GetValue(9);
      ClipData.CheckPng(item.Png, false, item.Width, item.Height);
    }
    else
    {
      if (!reader.IsDBNull(9)) throw new InvalidDataException("记录类型和附件不符。");
      ClipData.Validate(item.Text!, ClipData.MaxText);
    }
    byte[] digest = (byte[])reader.GetValue(10);
    byte[] original = item.Png ?? text!;
    if (item.ByteCount != original.Length || !ClipData.Hash(original).SequenceEqual(digest)) throw BadDigest();
    if (forUndo)
    {
      // 撤销应还原同一种记录，不能因原库元数据异常而悄悄改变类型或来源。
      if (item.Source != ClipData.Source(item.Source) ||
        (item.Png == null && ClipData.IsLink(item.Text!) != (item.Kind == ClipKind.Link)))
        throw new InvalidDataException("记录内容与元数据不符。");
      item.UndoDigest = digest;
      if (item.Png != null)
      {
        item.Thumbnail = (byte[])reader.GetValue(11);
        try { ClipData.CheckStoredThumbnail(item.Thumbnail); }
        catch (InvalidDataException) when (rebuildImage != null)
        {
          // 此处原图尺寸、长度和摘要均已确认。只用重建的缩略图，不采用解码器返回的原图。
          var rebuilt = DecodeImage(item.Png, digest, rebuildImage);
          if (rebuilt.Width != item.Width || rebuilt.Height != item.Height) throw BadDigest();
          item.Thumbnail = rebuilt.Thumbnail;
        }
      }
    }
    return item;
  }

  static ClipItem ReadItem(SqliteDataReader reader)
  {
    var item = ReadItem(reader, reader.GetString(4), reader.IsDBNull(8) ? null : reader.GetString(8));
    item.Note = ReadNote(reader.GetValue(9));
    // Keep the pin cursor valid if the last item of a page is deleted before the next query.
    if (reader.FieldCount == 11) item.CursorPinRank = reader.GetInt64(10);
    return item;
  }

  static ClipItem ReadItem(SqliteDataReader reader, string source, string? text) => new()
  {
    Id = reader.GetInt64(0),
    Kind = (ClipKind)reader.GetInt32(1),
    CreatedAt = reader.GetInt64(2),
    Pinned = reader.GetBoolean(3),
    Source = source,
    Width = reader.GetInt32(5),
    Height = reader.GetInt32(6),
    ByteCount = reader.GetInt64(7),
    Text = text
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
