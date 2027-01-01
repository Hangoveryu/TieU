using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;

namespace TieU.Storage;

internal static class Database
{
  internal const int ApplicationId = 0x54494555;
  internal const int Version = 2;
  static readonly Dictionary<string, string> Schema = new(StringComparer.Ordinal)
  {
    ["clips"] = """
      CREATE TABLE clips(
        id INTEGER PRIMARY KEY AUTOINCREMENT CHECK(id > 0),
        kind INTEGER NOT NULL CHECK(kind BETWEEN 0 AND 2),
        content TEXT,
        digest BLOB NOT NULL CHECK(length(digest)=32),
        source TEXT NOT NULL CHECK(length(source)<=160),
        created_at INTEGER NOT NULL CHECK(created_at BETWEEN 0 AND 253402300799999),
        pinned INTEGER NOT NULL DEFAULT 0 CHECK(pinned IN (0,1)),
        width INTEGER NOT NULL,
        height INTEGER NOT NULL,
        byte_count INTEGER NOT NULL CHECK(byte_count BETWEEN 1 AND 33554432),
        CHECK((kind=2 AND content IS NULL AND width BETWEEN 1 AND 16384 AND height BETWEEN 1 AND 16384 AND width*height<=16777216)
          OR (kind<>2 AND content IS NOT NULL AND length(content) BETWEEN 1 AND 1048576 AND width=0 AND height=0))
      ) STRICT
      """,
    ["image_data"] = """
      CREATE TABLE image_data(
        clip_id INTEGER PRIMARY KEY REFERENCES clips(id) ON DELETE CASCADE,
        thumb BLOB NOT NULL CHECK(length(thumb) BETWEEN 1 AND 524288),
        png BLOB NOT NULL CHECK(length(png) BETWEEN 1 AND 33554432)
      ) STRICT
      """,
    ["settings"] = """
      CREATE TABLE settings(
        key TEXT PRIMARY KEY CHECK(length(key) BETWEEN 1 AND 128),
        value TEXT NOT NULL CHECK(length(value)<=4096)
      ) STRICT
      """,
    // 类型放在前面会让短词搜索沿摘要索引随机回表，并对全量命中重新排序。
    ["clip_digest"] = "CREATE UNIQUE INDEX clip_digest ON clips(digest,kind)",
    ["clip_order"] = "CREATE INDEX clip_order ON clips(pinned DESC,created_at DESC,id DESC)",
    ["clip_expiry"] = "CREATE INDEX clip_expiry ON clips(created_at) WHERE pinned=0"
  };

  internal static SqliteConnection Open(string path)
  {
    NativeSqlite.Initialize();
    if (!StoreFiles.Inspect(path, false))
      StoreFiles.CreateFile(path, Create);

    // 在 SQLite 有机会创建日志或执行恢复之前，先排除旧版、空文件和未知应用的库。
    using (var file = StoreFiles.ReadFile(path, FileShare.ReadWrite | FileShare.Delete))
    {
      byte[] header = StoreFiles.Header(file);
      if (ClipData.BigEndian(header, 68) != ApplicationId || ClipData.BigEndian(header, 60) != Version)
        throw new InvalidDataException("数据库版本或应用标识不匹配，未覆盖原文件。");
      if (header[18] != header[19] || header[18] is not (1 or 2))
        throw new InvalidDataException("数据库日志格式无效。");
      if (header[18] == 1) StoreFiles.RejectWal(path);
    }
    var db = Connect(path, false);
    try
    {
      CheckSchema(db);
      CheckIntegrity(db);
      db.Execute("PRAGMA journal_mode=WAL; PRAGMA synchronous=FULL; PRAGMA secure_delete=ON; PRAGMA wal_autocheckpoint=1000");
      if (db.String("PRAGMA journal_mode") != "wal" || db.Number("PRAGMA synchronous") != 2
        || db.Number("PRAGMA secure_delete") != 1 || db.Number("PRAGMA auto_vacuum") != 2)
        throw new InvalidDataException("数据库可靠性设置不可用。");
      ClipStore.PrepareNotes(db);
      if (db.Value("SELECT 1 FROM settings WHERE key='sync:out'") != null)
        ClipStore.PrepareSync(db);
      return db;
    }
    catch
    {
      db.Dispose();
      throw;
    }
  }

  static void Create(string temp)
  {
    using var db = Connect(temp, false);
    db.Execute("PRAGMA auto_vacuum=INCREMENTAL; PRAGMA synchronous=FULL");
    using var transaction = db.BeginTransaction();
    db.Execute($"PRAGMA application_id={ApplicationId}; PRAGMA user_version={Version}");
    foreach (string sql in Schema.Values) db.Execute(sql);
    transaction.Commit();
    CheckSchema(db);
    CheckIntegrity(db);
  }

  internal static SqliteConnection Connect(string path, bool readOnly)
  {
    var options = new SqliteConnectionStringBuilder
    {
      DataSource = path,
      Mode = readOnly ? SqliteOpenMode.ReadOnly : SqliteOpenMode.ReadWrite,
      Pooling = false,
      Cache = SqliteCacheMode.Private,
      DefaultTimeout = 2,
      ForeignKeys = true
    };
    var db = new SqliteConnection(options.ConnectionString);
    try
    {
      db.Open();
      db.EnableExtensions(false);
      // SQLite 遇到文件权限不足时可能降为只读。主库必须确实可写，外来库必须确实只读。
      if (SQLitePCL.raw.sqlite3_db_readonly(db.Handle, "main") != (readOnly ? 1 : 0))
        throw new UnauthorizedAccessException("数据库访问模式不符合要求。");
      if (SQLitePCL.raw.sqlite3_db_config(db.Handle, SQLitePCL.raw.SQLITE_DBCONFIG_DEFENSIVE, 1, out int enabled) != 0
        || enabled != 1)
        throw new InvalidDataException("数据库防护设置不可用。");
      SQLitePCL.raw.sqlite3_limit(db.Handle, SQLitePCL.raw.SQLITE_LIMIT_ATTACHED, 0);
      SQLitePCL.raw.sqlite3_limit(db.Handle, SQLitePCL.raw.SQLITE_LIMIT_LENGTH, ClipData.MaxPng + ClipData.MaxThumb + 65536);
      db.Execute("PRAGMA trusted_schema=OFF; PRAGMA mmap_size=0; PRAGMA cache_size=-2048");
      if (readOnly) db.Execute("PRAGMA query_only=ON");
      if (db.Number("PRAGMA foreign_keys") != 1 || db.Number("PRAGMA trusted_schema") != 0)
        throw new InvalidDataException("数据库完整性设置不可用。");
      return db;
    }
    catch
    {
      db.Dispose();
      throw;
    }
  }

  internal static void CheckSchema(SqliteConnection db)
  {
    if (db.Number("PRAGMA application_id") != ApplicationId || db.Number("PRAGMA user_version") != Version
      || db.String("PRAGMA encoding") != "UTF-8")
      throw new InvalidDataException("数据库标识无效。");
    int count = 0;
    using (var cmd = db.Query("SELECT name,sql FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*'"))
    using (var reader = cmd.ExecuteReader())
      while (reader.Read())
      {
        if (!Schema.TryGetValue(reader.GetString(0), out var sql) || reader.GetString(1).Replace("\r\n", "\n") != sql.Replace("\r\n", "\n"))
          throw new InvalidDataException("数据库结构已更改。");
        count++;
      }
    if (count != Schema.Count) throw new InvalidDataException("数据库结构不完整。");

    // 键名损坏时按键读取会把已保存的隐私选项误认作缺省值。
    using var settings = db.Query("SELECT CAST(key AS BLOB), CAST(value AS BLOB) FROM settings");
    using var rows = settings.ExecuteReader();
    while (rows.Read())
    {
      ClipData.StoredSetting((byte[])rows.GetValue(0), key: true);
      ClipData.StoredSetting((byte[])rows.GetValue(1));
    }
  }

  internal static void CheckIntegrity(SqliteConnection db, bool full = false)
  {
    string check = full ? "PRAGMA integrity_check(1)" : "PRAGMA quick_check(1)";
    // 快速检查会漏掉错配的设置索引，导致读反隐私开关。只对小型设置表追加完整校验。
    if (db.String(check) != "ok" || (!full && db.String("PRAGMA integrity_check(settings)") != "ok")
      || db.Value("PRAGMA foreign_key_check") != null)
      throw new InvalidDataException("数据库完整性校验失败。");
  }

  internal static SqliteCommand Query(this SqliteConnection db, string sql, params (string key, object? value)[] args)
  {
    var cmd = db.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (key, value) in args) cmd.Parameters.AddWithValue("@" + key, value ?? DBNull.Value);
    return cmd;
  }

  internal static int Execute(this SqliteConnection db, string sql, params (string key, object? value)[] args)
  {
    using var cmd = db.Query(sql, args);
    return cmd.ExecuteNonQuery();
  }

  internal static object? Value(this SqliteConnection db, string sql, params (string key, object? value)[] args)
  {
    using var cmd = db.Query(sql, args);
    return cmd.ExecuteScalar();
  }

  internal static long Number(this SqliteConnection db, string sql, params (string key, object? value)[] args)
    => Convert.ToInt64(db.Value(sql, args));
  internal static string? String(this SqliteConnection db, string sql, params (string key, object? value)[] args)
    => db.Value(sql, args) as string;
}
