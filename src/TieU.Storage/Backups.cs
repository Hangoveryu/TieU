using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;

namespace TieU.Storage;

public sealed partial class ClipStore
{
  /// <summary>创建可单独移动、包含所有原图和已提交 WAL 记录的新文件。绝不替换已有文件。</summary>
  public void Backup(string destinationPath)
  {
    string destination = StoreFiles.LocalPath(destinationPath);
    if (string.Equals(path, destination, StringComparison.OrdinalIgnoreCase))
      throw new IOException("备份不能覆盖当前数据库。");
    StoreFiles.CreateFile(destination, temp =>
    {
      using (var copy = Database.Connect(temp, false))
      {
        copy.Execute("PRAGMA synchronous=FULL");
        db.BackupDatabase(copy);
        if (copy.String("PRAGMA journal_mode=DELETE") != "delete")
          throw new InvalidDataException("备份文件仍依赖外部日志。");
      }

      // 只记损坏的缩略图 ID，不在内存累计图片。修复工作只允许写入未发布的临时副本。
      var damaged = rebuildImage == null ? null : new List<long>();
      VerifyBackup(temp, damaged);
      if (damaged == null || damaged.Count == 0) return;
      using (var repair = Database.Connect(temp, false))
      {
        repair.Execute("PRAGMA synchronous=FULL");
        using var tx = repair.BeginTransaction();
        foreach (long id in damaged)
        {
          var row = ReadById(id, true, repair);
          if (row?.Thumbnail == null || repair.Execute("UPDATE image_data SET thumb=@thumb WHERE clip_id=@id",
            ("thumb", row.Thumbnail), ("id", id)) != 1) throw new InvalidDataException("未能重建缩略图。");
        }
        tx.Commit();
      }
      VerifyBackup(temp, null);
    });
  }

  void VerifyBackup(string temp, List<long>? damaged)
  {
    using var check = Database.Connect(temp, true);
    Database.CheckSchema(check);
    Database.CheckIntegrity(check, full: true);
    foreach (string table in new[] { "clips", "image_data", "settings" })
    {
      string count = "SELECT count(*) FROM " + table;
      if (check.Number(count) != db.Number(count))
        throw new InvalidDataException("备份记录数量不匹配。");
    }
    foreach (var _ in ReadCurrent(check, null, damaged)) { }
  }

  /// <summary>将独立的 1.x 库或 2.x 备份合并到当前库。失败时保留原库和已完成的导入前备份。</summary>
  public ImportResult Import(string sourceDatabasePath, string backupPath, Func<byte[], ImagePayload> decodeImage)
  {
    if (decodeImage == null) throw new ArgumentNullException(nameof(decodeImage));
    string sourcePath = StoreFiles.LocalPath(sourceDatabasePath);
    if (string.Equals(path, sourcePath, StringComparison.OrdinalIgnoreCase))
      throw new ArgumentException("无法导入正在使用的数据库。");
    using var handle = StoreFiles.ReadFile(sourcePath);
    StoreFiles.Inspect(sourcePath, true);
    byte[] header = StoreFiles.Header(handle);
    if (header[18] != 1 || header[19] != 1)
      throw new InvalidDataException("请选择已独立导出的数据库备份。");
    bool legacy = ClipData.BigEndian(header, 68) == 0 && ClipData.BigEndian(header, 60) == 0;
    using var source = Database.Connect(sourcePath, true);
    if (legacy) CheckLegacySchema(source);
    else Database.CheckSchema(source);
    Database.CheckIntegrity(source, full: true);

    string backup = StoreFiles.LocalPath(backupPath);
    Backup(backup);
    using var keepBackup = StoreFiles.ReadFile(backup);
    using var tx = db.BeginTransaction();
    // A missing preference also has a meaning: existing local history gets five days.
    // Importing a one-day backup must never shorten that retention period.
    bool wasEmpty = db.Number("SELECT NOT EXISTS(SELECT 1 FROM clips)") != 0;
    using var writer = new ClipWriter(db);
    var result = new ImportResult { IsLegacy = legacy };
    var records = legacy ? ReadLegacy(source, Path.GetDirectoryName(sourcePath)!, decodeImage)
      : ReadCurrent(source, decodeImage);
    foreach (var (item, hash) in records)
    {
      if (writer.Save(item, hash, true)) result.Added++;
      else result.Merged++;
      if (item.Kind == ClipKind.Image) result.Images++;
    }
    if (result.Added + result.Merged != source.Number("SELECT count(*) FROM clips"))
      throw new InvalidDataException("来源记录数校验失败。");
    result.Settings = ImportSettings(source, wasEmpty);
    tx.Commit();
    return result;
  }

  int ImportSettings(SqliteConnection source, bool wasEmpty)
  {
    int count = 0;
    foreach (string key in new[] { "retention_days", "theme" })
    {
      if ((key == "retention_days" && !wasEmpty) || GetSetting(key) != null) continue;
      object? raw = source.Value("SELECT CAST(value AS BLOB) FROM settings WHERE key=@key AND typeof(value)='text'", ("key", key));
      if (!(raw is byte[] bytes)) continue;
      string value = Decode(bytes);
      if (!ValidSetting(key, value)) continue;
      SetSetting(key, value);
      count++;
    }
    return count;
  }

  static IEnumerable<(ClipItem item, byte[] hash)> ReadCurrent(SqliteConnection source,
    Func<byte[], ImagePayload>? decodeImage, List<long>? damaged = null)
  {
    using var cmd = source.Query("""
      SELECT id,kind,CAST(content AS BLOB),digest,CAST(source AS BLOB),created_at,pinned,width,height,byte_count,png,thumb
      FROM clips LEFT JOIN image_data ON clip_id=id ORDER BY id
      """);
    using var reader = cmd.ExecuteReader();
    while (reader.Read())
    {
      var kind = (ClipKind)reader.GetInt32(1);
      string sourceName = Decode((byte[])reader.GetValue(4));
      long time = reader.GetInt64(5);
      var digest = (byte[])reader.GetValue(3);
      ClipItem item;
      if (kind == ClipKind.Image)
      {
        if (reader.IsDBNull(10) || reader.IsDBNull(11))
          throw new InvalidDataException("备份缺失图片附件。");
        byte[] png = (byte[])reader.GetValue(10);
        int width = reader.GetInt32(7);
        int height = reader.GetInt32(8);
        ClipData.CheckPng(png, false, width, height);
        if (png.Length != reader.GetInt64(9) || !ClipData.Hash(png).SequenceEqual(digest)) throw BadDigest();
        ImagePayload payload;
        if (decodeImage != null)
        {
          // 导入始终从已核验原图重建缩略图。外来预览无需信任或解码。
          payload = DecodeImage(png, digest, decodeImage);
          if (payload.Width != width || payload.Height != height) throw BadDigest();
        }
        else
        {
          byte[] thumb = (byte[])reader.GetValue(11);
          try { ClipData.CheckStoredThumbnail(thumb); }
          catch (InvalidDataException) when (damaged != null)
          {
            damaged.Add(ReadId(reader));
            continue;
          }
          payload = new ImagePayload(png, thumb, width, height);
        }
        item = ClipData.Image(payload, sourceName, time);
      }
      else
      {
        if (!reader.IsDBNull(10)) throw new InvalidDataException("记录类型和附件不符。");
        item = ClipData.Text(Decode((byte[])reader.GetValue(2)), sourceName, time);
        if (!ClipData.Digest(item).SequenceEqual(digest)) throw BadDigest();
      }
      if (item.Source != sourceName || item.Kind != kind || item.ByteCount != reader.GetInt64(9))
        throw new InvalidDataException("备份内容与元数据不符。");
      item.Id = ReadId(reader);
      item.Pinned = reader.GetBoolean(6);
      yield return (item, digest);
    }
  }

  static ImagePayload DecodeImage(byte[] png, byte[] digest, Func<byte[], ImagePayload> decodeImage)
  {
    ClipData.CheckPng(png, false);
    var result = decodeImage(png);
    if (result == null || result.Png == null || result.Png.Length != png.Length ||
      !ClipData.Hash(result.Png).SequenceEqual(digest) ||
      (!ReferenceEquals(result.Png, png) && !png.SequenceEqual(result.Png)))
      throw new InvalidDataException("图片验证未保留原始 PNG。");
    ClipData.CheckStoredThumbnail(result.Thumbnail);
    return result;
  }

  static long ReadId(SqliteDataReader reader)
  {
    if (reader.GetValue(0) is long id && id > 0 && id != long.MaxValue) return id;
    throw new InvalidDataException("记录编号无效。");
  }

  static string Decode(byte[] bytes)
  {
    try { return ClipData.Utf8.GetString(bytes); }
    catch (DecoderFallbackException) { throw new InvalidDataException("来源库中文字编码无效。"); }
  }

  static InvalidDataException BadDigest() => new("记录摘要校验失败。");
}
