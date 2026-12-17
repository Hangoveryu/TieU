using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;

namespace TieU.Storage;

public sealed class LegacyTextLimitException : ArgumentException
{
  public int Limit => ClipData.MaxText;
  internal LegacyTextLimitException() : base("旧版文字记录超过单条长度限制。") { }
}

public sealed partial class ClipStore
{
  static void CheckLegacySchema(SqliteConnection source)
  {
    if (source.Number("PRAGMA application_id") != 0 || source.Number("PRAGMA user_version") != 0
      || source.String("PRAGMA encoding") != "UTF-8")
      throw new InvalidDataException("无法识别旧版数据库。");
    using (var cmd = source.Query("SELECT type,name,sql FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*'"))
    using (var reader = cmd.ExecuteReader())
    {
      while (reader.Read())
      {
        string name = reader.GetString(1);
        if (reader.GetString(0) == "table" && (name == "clips" || name == "settings")
          && reader.GetString(2).StartsWith("CREATE TABLE ", StringComparison.OrdinalIgnoreCase)) continue;
        if (reader.GetString(0) == "index" && name is "idx_clips_created_at" or "idx_clips_pinned" or "idx_clips_type") continue;
        throw new InvalidDataException("旧库含有不支持的数据库对象。");
      }
    }
    // 旧版主键必须是 id 和 key。生成列即使复用了相同的列名和类型也不可信。
    var clips = source.String("""
      SELECT group_concat(name||':'||upper(type),',') FROM pragma_table_xinfo('clips')
      WHERE hidden=0 AND pk=(name='id')
      """);
    var settings = source.String("""
      SELECT group_concat(name||':'||upper(type),',') FROM pragma_table_xinfo('settings')
      WHERE hidden=0 AND pk=(name='key')
      """);
    if (clips != "id:INTEGER,type:TEXT,content:TEXT,image_path:TEXT,thumb_path:TEXT,content_hash:TEXT,created_at:INTEGER,pinned:INTEGER"
      || settings != "key:TEXT,value:TEXT" || source.Number("SELECT count(*) FROM pragma_table_xinfo('clips')") != 8
      || source.Number("SELECT count(*) FROM pragma_table_xinfo('settings')") != 2)
      throw new InvalidDataException("旧库表结构不完整或不匹配。");
  }

  static IEnumerable<(ClipItem item, byte[] hash)> ReadLegacy(SqliteConnection source, string root,
    Func<byte[], ImagePayload> decodeImage)
  {
    using var cmd = source.Query("""
      SELECT id,type,CAST(content AS BLOB),CAST(image_path AS BLOB),content_hash,created_at,pinned,
        typeof(content),typeof(image_path)
      FROM clips ORDER BY id
      """);
    using var reader = cmd.ExecuteReader();
    while (reader.Read())
    {
      if (reader.GetValue(1) is not string type || reader.GetValue(5) is not long created
        || reader.GetValue(6) is not long pin || (pin != 0 && pin != 1)
        || reader.GetValue(4) is not string hex || hex.Length != 64)
        throw new InvalidDataException("旧版记录的时间、置顶或摘要无效。");

      ClipItem item;
      byte[] digest;
      if (type == "text" && reader.GetString(7) == "text" && reader.IsDBNull(3))
      {
        string text = Decode((byte[])reader.GetValue(2));
        if (text.Length > ClipData.MaxText) throw new LegacyTextLimitException();
        item = ClipData.Text(text, "", created);
        digest = ClipData.Digest(item);
        VerifyHash(hex, digest);
      }
      else if (type == "image" && reader.GetString(8) == "text" && reader.IsDBNull(2))
      {
        byte[] png = ReadOriginal(root, Decode((byte[])reader.GetValue(3)));
        digest = ClipData.Hash(png);
        VerifyHash(hex, digest);
        item = ClipData.Image(DecodeImage(png, digest, decodeImage), "", created);
      }
      else throw new InvalidDataException("旧版记录类型或内容无效。");
      item.Id = ReadId(reader);
      item.Pinned = pin == 1;
      yield return (item, digest);
    }
  }

  static void VerifyHash(string hex, byte[] digest)
  {
    if (!string.Equals(hex, BitConverter.ToString(digest).Replace("-", ""), StringComparison.OrdinalIgnoreCase))
      throw BadDigest();
  }

  static byte[] ReadOriginal(string root, string recorded)
  {
    // 旧库可随整个目录搬家。只复用受限文件名，绝不打开记录中的绝对路径或旧缩略图路径。
    if (recorded.Length > 32767) throw new InvalidDataException("旧版图片路径过长。");
    string path = recorded.Replace('/', '\\');
    string[] parts = path.Split('\\');
    string name = parts[parts.Length - 1];
    string digits = name.Length > 4 ? name.Substring(0, name.Length - 4) : "";
    if (path.StartsWith("\\", StringComparison.Ordinal) || recorded.Contains("://")
      || path.IndexOf('\0') >= 0 || path.IndexOf(':', Math.Min(path.Length, 2)) >= 0
      || parts.Any(part => part is "" or "." or "..") || parts.Length < 3
      || !string.Equals(parts[parts.Length - 3], "images", StringComparison.OrdinalIgnoreCase)
      || !string.Equals(parts[parts.Length - 2], "originals", StringComparison.OrdinalIgnoreCase)
      || !name.EndsWith(".png", StringComparison.OrdinalIgnoreCase)
      || digits.Length < 1 || digits.Length > 15 || digits.Any(c => c < '0' || c > '9'))
      throw new InvalidDataException("旧版图片路径不符合约定。");
    string file = StoreFiles.LocalPath(Path.Combine(root, "images", "originals", name));
    using var handle = StoreFiles.ReadFile(file);
    if (handle.Length <= 0 || handle.Length > ClipData.MaxPng)
      throw new InvalidDataException("旧版图片超过大小限制或为空。");
    var data = new byte[(int)handle.Length];
    int offset = 0;
    while (offset < data.Length)
    {
      int count = handle.Read(data, offset, data.Length - offset);
      if (count == 0) throw new InvalidDataException("旧版图片读取不完整。");
      offset += count;
    }
    return data;
  }
}
