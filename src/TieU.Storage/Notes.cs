using System;
using System.Globalization;
using System.IO;
using Microsoft.Data.Sqlite;

namespace TieU.Storage;

public sealed partial class ClipStore
{
  public const int MaxNoteLength = 80;

  // 2.x 会严格比对 sqlite_schema。复用设置表的保留键，旧版仍可打开同一个数据库。
  // 额外绑定内容摘要，避免旧版清理/恢复后把备注关联到同一编号的另一项。
  const string NoteKeySql = "'note:'||clips.id||':'||hex(clips.digest)";
  const string NoteSql = "(SELECT CAST(value AS BLOB) FROM settings WHERE key=" + NoteKeySql + ")";
  const string NoteOwner = "clips.id=CAST(substr(settings.key,6) AS INTEGER) AND settings.key=" + NoteKeySql;

  // 从稀疏的备注键范围出发，仅为匹配项核对主键与摘要。没有备注时正文搜索仍走原查询。
  const string MatchingNotes = $"""
    SELECT clips.id FROM settings CROSS JOIN clips
    WHERE settings.key GLOB 'note:*' AND settings.value LIKE @pattern ESCAPE '\' AND {NoteOwner}
    """;

  bool HasNotes() => db.Number("SELECT EXISTS(SELECT 1 FROM settings WHERE key GLOB 'note:*')") != 0;

  internal static void PrepareNotes(SqliteConnection connection)
  {
    // 临时触发器仅对本连接有效，与单条删除、到期和批量清空同事务，无需更改磁盘结构。
    connection.Execute("""
      CREATE TEMP TRIGGER delete_note AFTER DELETE ON main.clips BEGIN
        DELETE FROM settings WHERE key='note:'||OLD.id||':'||hex(OLD.digest);
      END
      """);
    // 旧版本不知道备注。仅检测到孤立键时才申请写锁，并在锁内重新判断归属。
    const string orphan = "key GLOB 'note:*' AND NOT EXISTS(SELECT 1 FROM clips WHERE " + NoteOwner + ")";
    if (connection.Value("SELECT 1 FROM settings WHERE " + orphan + " LIMIT 1") != null)
      connection.Execute("DELETE FROM settings WHERE " + orphan);
  }

  static string CleanNote(string note)
  {
    ClipData.Validate(note, MaxNoteLength, allowEmpty: true);
    bool visible = false;
    for (int i = 0; i < note.Length; i++)
    {
      char ch = note[i];
      var category = CharUnicodeInfo.GetUnicodeCategory(note, i);
      // 保留组合表情和文字中用到的连接符，其他方向和格式控制符不进入列表。
      if (category is UnicodeCategory.Control or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator ||
        (category == UnicodeCategory.Format && ch is not ('\u200c' or '\u200d')))
        throw new ArgumentException("备注仅支持单行可见文字。", nameof(note));
      if (category != UnicodeCategory.Format && !char.IsWhiteSpace(ch)) visible = true;
      if (char.IsHighSurrogate(ch)) i++;
    }
    if (!visible && !string.IsNullOrWhiteSpace(note)) throw new ArgumentException("备注不可仅含连接符。", nameof(note));
    return note.Trim();
  }

  static string ReadNote(object? raw)
  {
    if (raw is null or DBNull) return "";
    string note = Decode((byte[])raw);
    try
    {
      if (note.Length == 0 || CleanNote(note) != note) throw new InvalidDataException("备注格式无效。");
      return note;
    }
    catch (ArgumentException) { throw new InvalidDataException("备注内容无效。"); }
  }

  /// <summary>保存单行备注，空白表示清除。已删除或过期的记录返回 false。</summary>
  public bool SetNote(long id, string note)
  {
    string value = CleanNote(note);
    using var tx = db.BeginTransaction();
    string? key = db.String("SELECT " + NoteKeySql + " FROM clips WHERE id=@id", ("id", id));
    if (key == null) return false;
    if (value.Length == 0)
      db.Execute("DELETE FROM settings WHERE key=@key", ("key", key));
    else
      db.Execute("""
        INSERT INTO settings(key,value) VALUES(@key,@value)
        ON CONFLICT(key) DO UPDATE SET value=excluded.value WHERE value<>excluded.value
        """, ("key", key), ("value", value));
    tx.Commit();
    return true;
  }

  // 导入与撤销均使用重新分配后的本机 ID。已填写的本机备注优先。
  void MergeNote(long id, string note)
  {
    if (note.Length != 0)
      db.Execute("INSERT INTO settings(key,value) SELECT " + NoteKeySql +
        ",@note FROM clips WHERE id=@id ON CONFLICT(key) DO NOTHING", ("id", id), ("note", note));
  }
}
