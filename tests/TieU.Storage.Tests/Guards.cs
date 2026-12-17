using System;
using System.IO;
using System.Linq;
using System.Text;
using Microsoft.Data.Sqlite;
using TieU.Storage;

namespace TieU.Storage.Tests;

internal static partial class Program
{
  static void StoredSettings()
  {
    int test = 0;
    foreach (string damage in new[]
    {
      "value=CAST(x'617070ff' AS TEXT)",
      "value=CAST(x'3000' AS TEXT)",
      "key=CAST(x'ff' AS TEXT)",
      "key=CAST(x'6100' AS TEXT)"
    })
    {
      string file = Temp($"damaged-setting-{++test}.db");
      string backup = Temp($"bad-setting-backup-{test}.db");
      using (var store = new ClipStore(file))
      {
        store.SetSetting("excluded", "应用\ufffd");
        Check(store.GetSetting("excluded") == "应用\ufffd");
        string source = Temp($"damaged-settings-source-{test}.db");
        store.Backup(source);
        using (var edit = OpenFile(source)) Sql(edit, "UPDATE settings SET " + damage);
        Reject<InvalidDataException>(() => store.Import(source, backup, Decode));
        Check(!File.Exists(backup) && store.GetSetting("excluded") == "应用\ufffd");
        using (var edit = OpenFile(file)) Sql(edit, "UPDATE settings SET " + damage);
        if (test <= 2) Reject<InvalidDataException>(() => store.GetSetting("excluded"));
        Reject<InvalidDataException>(() => store.Backup(backup));
        Check(!File.Exists(backup));
      }
      Reject<InvalidDataException>(() => new ClipStore(file));
    }
    Console.WriteLine("PASS malformed setting keys and values rejected, valid replacement character retained");
  }

  static void NeverReuseImportedIds()
  {
    string file = Temp("old-panel.db");
    string archive = Temp("different-ids.db");
    using (var source = new ClipStore(Temp("for-old-panel.db")))
    {
      foreach (string text in new[] { "one", "two", "discard", "four" }) source.RecordText(text, "", Now);
      source.Delete(new long[] { 3 });
      source.Backup(archive);
    }
    using var panel = new ClipStore(file);
    panel.RecordText("expired 1", "", Now - 1);
    panel.RecordText("expired 2", "", Now - 1);
    var old = panel.ReadPanel(new ClipQuery(), 64);
    Check(old.order.SequenceEqual(new long[] { 2, 1 }));
    using (var other = new ClipStore(file))
    {
      Check(other.Expire(Now) == 2);
      Check(other.Import(archive, Temp("id-before.db"), Decode).Added == 3);
    }
    Check(panel.Get(1) == null && panel.Delete(old.order).Count == 0);
    Check(panel.ReadPage(old.order, 0, 64, "").All(row => row == null));
    var added = panel.Find(new ClipQuery());
    Check(added.All(row => row.Id > 2) && added.Select(row => row.Text).SequenceEqual(new[] { "four", "two", "one" }));
    var undo = panel.Delete(new[] { added[0].Id });
    Check(panel.RestoreDeleted(undo) == 1 && panel.Get(added[0].Id)!.Text == "four");
    Check(panel.Import(archive, Temp("id-again.db"), Decode).Merged == 3);

    string oldFile = Legacy("existing-sequence");
    Check(panel.ClearUnpinned() == 3);
    var merged = panel.Import(oldFile, Temp("id-legacy.db"), Decode);
    var migrated = panel.Find(new ClipQuery());
    Check(merged.Added == 3 && merged.Merged == 1 && migrated.All(item => item.Id > added.Max(row => row.Id)));
    Check(migrated.Count(item => item.Pinned) == 2 && migrated[0].Text == "  旧文字\n");
    Console.WriteLine("PASS imported rows never reuse IDs of expired or cleared records, stable tie order and undo");
  }

  static void ImportAfterConcurrentUpdate()
  {
    string path = Temp("concurrent-import.db");
    string archive = Temp("concurrent-source.db");
    string before = Temp("concurrent-before.db");
    using (var source = new ClipStore(Temp("concurrent-external.db")))
    {
      source.RecordText("same", "external", Now + 2);
      source.Backup(archive);
    }
    using (var setup = new ClipStore(path))
    {
      setup.RecordText("same", "initial", Now);
      setup.RecordImage(Decode(Png()), "", Now);
    }
    using (var edit = OpenFile(path)) Sql(edit, "UPDATE image_data SET thumb=x'00'");
    using var other = new ClipStore(path);
    bool changed = false;
    using var target = new ClipStore(path, png =>
    {
      // 在导入前备份修复缩略图时制造另一连接的提交。两个数据库的记录数仍相等。
      if (!changed)
      {
        other.RecordText("same", "intervening", Now + 1);
        changed = true;
      }
      return Decode(png);
    });
    Reject<InvalidOperationException>(() => target.Import(archive, before, Decode));
    Check(changed && target.Get(1)!.Source == "intervening");
    using (var saved = new ClipStore(before)) Check(saved.Get(1)!.Source == "initial");
    string retry = Temp("concurrent-retry.db");
    Check(target.Import(archive, retry, Decode).Merged == 1 && target.Get(1)!.Source == "external");
    using (var saved = new ClipStore(retry)) Check(saved.Get(1)!.Source == "intervening");
    Console.WriteLine("PASS import stops on same-count change during backup and succeeds with a fresh backup");
  }

  static void MismatchedWal()
  {
    string source = Temp("standalone-original.db");
    string archive = Temp("standalone-copy.db");
    string wrong = Temp("unrelated.db");
    using (var store = new ClipStore(source))
    {
      store.RecordText("expected", "", Now);
      store.Backup(archive);
    }
    using (var other = new ClipStore(wrong))
    {
      other.RecordText("unrelated", "", Now);
      using var wal = new FileStream(wrong + "-wal", FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
      using var copy = new FileStream(archive + "-wal", FileMode.CreateNew, FileAccess.Write);
      wal.CopyTo(copy);
    }
    string hash = Hash(File.ReadAllBytes(archive));
    string walHash = Hash(File.ReadAllBytes(archive + "-wal"));
    Reject<InvalidDataException>(() => new ClipStore(archive));
    Check(Hash(File.ReadAllBytes(archive)) == hash && Hash(File.ReadAllBytes(archive + "-wal")) == walHash);
    string isolated = Temp("archive-isolated.db");
    File.Copy(archive, isolated);
    using var clean = new ClipStore(isolated);
    Check(clean.Get(1)!.Text == "expected");
    string shared = Temp("archive-shm.db");
    File.Copy(archive, shared);
    File.WriteAllBytes(shared + "-shm", new byte[32]);
    Reject<InvalidDataException>(() => new ClipStore(shared));
    Check(Hash(File.ReadAllBytes(shared)) == hash);
    foreach (byte format in new byte[] { 2, 3 })
    {
      string unknown = Temp($"journal-version-{format}.db");
      var bytes = File.ReadAllBytes(archive);
      bytes[18] = format;
      if (format == 3) bytes[19] = 3;
      File.WriteAllBytes(unknown, bytes);
      Reject<InvalidDataException>(() => new ClipStore(unknown));
      Check(File.ReadAllBytes(unknown).SequenceEqual(bytes));
    }
    Console.WriteLine("PASS standalone rollback-mode copy refuses mismatched WAL and SHM before recovery");
  }

  // 仅在同一合成库中回放旧版索引页。结构仍然完整，快速检查不能发现索引和主表不符。
  static void ReplayOldIndexPage(string file, string index, Action<SqliteConnection> change)
  {
    int length, offset;
    using (var read = OpenFile(file))
    {
      length = checked((int)read.Number("PRAGMA page_size"));
      long pageNumber = read.Number("SELECT rootpage FROM sqlite_schema WHERE name=@index", ("index", index));
      offset = checked(length * ((int)pageNumber - 1));
    }
    byte[] page = File.ReadAllBytes(file).Skip(offset).Take(length).ToArray();
    Check(page.Length == length && offset >= length);
    using (var edit = OpenFile(file))
    {
      change(edit);
      Database.CheckIntegrity(edit, full: true);
    }
    using (var edit = File.OpenWrite(file))
    {
      edit.Position = offset;
      edit.Write(page, 0, page.Length);
    }
    using (var read = OpenFile(file))
    {
      Check(read.String("PRAGMA quick_check(1)") == "ok");
      Reject<InvalidDataException>(() => Database.CheckIntegrity(read, full: true));
    }
  }

  static void StaleSettingsIndex()
  {
    string file = Temp("stale-settings.db");
    using (var initial = new ClipStore(file))
    {
      initial.SetSetting("protect", "1");
      initial.SetSetting("images", "0");
    }
    ReplayOldIndexPage(file, "sqlite_autoindex_settings_1", edit =>
      Sql(edit, "DELETE FROM settings; INSERT INTO settings VALUES('images','0'),('protect','1')"));
    Reject<InvalidDataException>(() => new ClipStore(file));
    Console.WriteLine("PASS mismatched settings index rejected before privacy preferences are read");
  }

  static void StaleDigestIndex()
  {
    string file = Temp("stale-index.db");
    using (var initial = new ClipStore(file)) initial.RecordText("firstA", "old", Now);
    // 两条不同原文长度相同，单按长度无法区分。
    ReplayOldIndexPage(file, "clip_digest", edit =>
      Sql(edit, "UPDATE clips SET content='firstB',digest=@hash WHERE id=1",
        ("hash", ClipData.Hash(Encoding.UTF8.GetBytes("firstB")))));
    using var store = new ClipStore(file);
    Check(store.Get(1)!.Text == "firstB");
    Reject<InvalidDataException>(() => store.RecordText("firstA", "new", Now + 1));
    Check(store.Get(1)!.Text == "firstB" && store.Get(1)!.Source == "old" && store.Get(1)!.CreatedAt == Now);
    Console.WriteLine("PASS stale digest index cannot overwrite verified same-length original");
  }

  static void LockedWriter()
  {
    string file = Temp("locked-writer.db");
    using var store = new ClipStore(file);
    long id = store.RecordText("duplicate", "initial", Now).Id;
    using (var other = OpenFile(file))
    using (var held = other.BeginTransaction(deferred: false))
    {
      try
      {
        store.RecordText("duplicate", "ignored", Now + 1);
        throw new InvalidOperationException("Write was not blocked");
      }
      catch (SqliteException error) { Check(error.SqliteErrorCode is 5 or 6); }
    }
    Check(store.Get(id)!.Source == "initial" && store.Count(new ClipQuery()) == 1);
    Check(store.RecordText("duplicate", "retried", Now + 2).Id == id && store.Get(id)!.Source == "retried");
    Console.WriteLine("PASS busy writer timed out without mutating history, retry succeeded after release");
  }
}
