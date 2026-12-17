using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Microsoft.Data.Sqlite;
using TieU.Storage;

namespace TieU.Storage.Tests;

internal static partial class Program
{
  static void DamagedFiles()
  {
    Reject<ArgumentException>(() => new ClipStore("relative.db"));
    Reject<ArgumentException>(() => new ClipStore(@"\\host\share\history.db"));
    Reject<ArgumentException>(() => new ClipStore(Temp("history.db:extra")));
    Reject<ArgumentException>(() => new ClipStore(Temp("history.db-wal")));
    string empty = Temp("empty.db");
    string raw = Temp("random.db");
    string other = Temp("unknown.db");
    string altered = Temp("altered.db");
    string version = Temp("version.db");
    string broken = Temp("broken.db");
    string old = Legacy("identity");
    File.WriteAllBytes(empty, Array.Empty<byte>());
    File.WriteAllBytes(raw, Enumerable.Repeat((byte)42, 8192).ToArray());
    using (var plain = OpenFile(other)) Sql(plain, "CREATE TABLE not_tieu(value TEXT)");
    using (var db = new ClipStore(Temp("valid.db")))
    {
      db.RecordText("preserve", "", Now);
      db.Backup(altered);
      db.Backup(version);
      db.Backup(broken);
      foreach (string suffix in new[] { "-shm", "-journal", "-wal" })
        Reject<ArgumentException>(() => db.Backup(Temp("valid.db" + suffix)));
    }
    using (var plain = OpenFile(altered)) Sql(plain,"CREATE TRIGGER foreign_trigger AFTER INSERT ON clips BEGIN SELECT 1; END");
    using (var plain = OpenFile(version)) Sql(plain, "PRAGMA user_version=99");
    using (var fd = File.OpenWrite(broken)) fd.SetLength(fd.Length - 4096);
    foreach (string current in new[] { empty, raw, other, altered, version, old, broken })
    {
      string before = Hash(File.ReadAllBytes(current));
      try
      {
        using var unexpected = new ClipStore(current);
        throw new InvalidOperationException("Corrupt database accepted");
      }
      catch (InvalidDataException) { }
      catch (SqliteException) { }
      Check(Hash(File.ReadAllBytes(current)) == before);
    }
    string orphan = Temp("orphan.db");
    File.WriteAllBytes(orphan + "-wal", new byte[] { 1, 2 });
    Reject<InvalidDataException>(() => new ClipStore(orphan));
    Check(!File.Exists(orphan) && File.Exists(orphan + "-wal"));
    string locked = Temp("valid.db");
    using (File.Open(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
      Reject<IOException>(() => new ClipStore(locked));
    var attrs = File.GetAttributes(locked);
    try
    {
      File.SetAttributes(locked, attrs | FileAttributes.ReadOnly);
      Reject<UnauthorizedAccessException>(() => new ClipStore(locked));
    }
    finally { File.SetAttributes(locked, attrs); }
    Console.WriteLine("PASS no overwrite of old, locked, read-only, truncated, unknown, redirected or zero-byte files");
  }

  static void DamagedContent()
  {
    string file = Temp("damaged-content.db");
    using (var db = new ClipStore(file))
    {
      db.RecordText("one", "", Now);
      db.RecordText("two", "", Now);
      db.RecordImage(Decode(Png()), "", Now);
    }
    // 模拟页面结构仍然完整，但一条正文和一个缩略图损坏。
    using (var plain = OpenFile(file))
      Sql(plain, "UPDATE clips SET content='bad' WHERE id=2; UPDATE image_data SET thumb=x'00' WHERE clip_id=3");
    using var store = new ClipStore(file);
    Reject<InvalidDataException>(() => store.Get(2));
    Reject<InvalidDataException>(() => store.GetThumbnail(3));
    Reject<InvalidDataException>(() => store.Delete(new long[] { 1, 2 }));
    Check(store.Count(new ClipQuery()) == 3 && store.Get(1)!.Text == "one");
    string copy = Temp("refused-export.db");
    Reject<InvalidDataException>(() => store.Backup(copy));
    Check(!File.Exists(copy) && !Directory.EnumerateFiles(Root, ".tieu-*").Any());
    Console.WriteLine("PASS bad content and thumbnail rejected, multi-delete rolled back, no invalid backup published");
  }

  static void DiskFull()
  {
    string file = Temp("limited.db");
    using (var store = new ClipStore(file))
    {
      store.RecordText("committed", "", Now);
      var db = (SqliteConnection)typeof(ClipStore).GetField("db", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store);
      // 仅对测试连接设 SQLite 页数上限，模拟 SQLITE_FULL，不消耗系统剩余磁盘。
      Sql(db, "PRAGMA max_page_count=1");
      try
      {
        store.RecordText(new string('x', 256 * 1024), "", Now + 1);
        throw new InvalidOperationException("Write unexpectedly succeeded");
      }
      catch (SqliteException ex) { Check(ex.SqliteErrorCode == 13); }
      Check(store.Count(new ClipQuery()) == 1 && store.Get(1)!.Text == "committed");
      // 第一条文字和图片均能写入。最后一条大文本超出页数上限时整批都必须作废。
      string old = Legacy("full-during-import");
      string large = new string('x', 256 * 1024);
      using (var legacy = OpenFile(old))
        Sql(legacy, "UPDATE clips SET content=@value, content_hash=@hash WHERE id=4",
          ("value", large), ("hash", Hash(Encoding.UTF8.GetBytes(large))));
      string before = Temp("before-full.db");
      bool sawImage = false;
      try
      {
        store.Import(old, before, bytes => { sawImage = true; return Decode(bytes); });
        throw new InvalidOperationException("Import unexpectedly succeeded");
      }
      catch (SqliteException ex) { Check(ex.SqliteErrorCode == 13); }
      Check(sawImage && store.Count(new ClipQuery()) == 1 && store.Get(1)!.Text == "committed");
      Check(store.GetSetting("theme") == null && store.GetThumbnail(3) == null);
      using (var safe = new ClipStore(before)) Check(safe.Count(new ClipQuery()) == 1 && safe.Get(1)!.Text == "committed");
      Sql(db, "PRAGMA max_page_count=100000");
      Check(store.RecordText("recovered", "", Now + 2).Id == 2);
    }
    using var reopened = new ClipStore(file);
    Check(reopened.Count(new ClipQuery()) == 2);
    Console.WriteLine("PASS SQLite page limit rollback of writes and full import, verified recovery copy and retry");
  }

  static void ComponentAndCrash()
  {
    string runtime = Temp("isolated");
    Directory.CreateDirectory(runtime);
    string binary = Assembly.GetExecutingAssembly().Location;
    string exe = Path.Combine(runtime, Path.GetFileName(binary));
    File.Copy(binary, exe);
    File.Copy(binary + ".config", exe + ".config");
    foreach (string dep in Directory.GetFiles(AppDomain.CurrentDomain.BaseDirectory, "*.dll"))
      File.Copy(dep, Path.Combine(runtime, Path.GetFileName(dep)));
    string sqlite = Path.Combine(runtime, "sqlite3.dll");
    Check(Hash(File.ReadAllBytes(sqlite)) == "1f6993a4eb45403b6bf7145a1f08193634aea21b69b84ee8ce5ce2861e7ac94d");
    string file = Path.Combine(runtime, "crash.db");
    int Run(string argument)
    {
      using var process = Process.Start(new ProcessStartInfo(exe, argument) { UseShellExecute = false, CreateNoWindow = true });
      if (!process.WaitForExit(15000))
      {
        process.Kill();
        throw new TimeoutException("Synthetic storage child did not exit");
      }
      return process.ExitCode;
    }
    File.WriteAllBytes(sqlite, new byte[16]);
    Check(Run("--invalid") == 17 && !File.Exists(file));
    File.Copy(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "sqlite3.dll"), sqlite, true);
    Check(Run("--crash") != 0 && File.Exists(file + ".ready") && new FileInfo(file + "-wal").Length > 32);
    using var target = new ClipStore(file);
    Check(target.Count(new ClipQuery()) == 1 && target.Get(1)!.Text == "committed");
    Check(target.RecordText("after recovery", "", Now).Id == 2);
    Console.WriteLine("PASS changed native DLL rejected and WAL recovery after abrupt child exit");
  }

  static int Child(string argument)
  {
    string folder = AppDomain.CurrentDomain.BaseDirectory;
    if (new DirectoryInfo(folder).Name != "isolated" || !new DirectoryInfo(folder).Parent!.Name.StartsWith("synthetic-"))
      return 1;
    try
    {
      var store = new ClipStore(Path.Combine(folder, "crash.db"));
      if (argument != "--crash") return 1;
      store.RecordText("committed", "", Now);
      var db = (SqliteConnection)typeof(ClipStore).GetField("db", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(store);
      Sql(db, "BEGIN IMMEDIATE; UPDATE clips SET content='uncommitted' WHERE id=1");
      // Environment.Exit 会运行部分释放逻辑并收回 WAL。只强制结束此隔离子进程自身。
      File.WriteAllText(Path.Combine(folder, "crash.db.ready"), "ok");
      Process.GetCurrentProcess().Kill();
      GC.KeepAlive(store);
    }
    catch (InvalidDataException) when (argument == "--invalid") { return 17; }
    catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); return 1; }
    return 1;
  }
}
