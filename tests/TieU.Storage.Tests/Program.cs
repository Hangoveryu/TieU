using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;
using TieU.Storage;

namespace TieU.Storage.Tests;

internal static partial class Program
{
  const long Now = 1797465600000;
  static readonly string Root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "synthetic-" + Guid.NewGuid().ToString("N"));

  static int Main(string[] args)
  {
    if (args.Length == 1) return Child(args[0]);
    Directory.CreateDirectory(Root);
    try
    {
      Core();
      PagingAndFilters();
      PinOrder();
      Notes();
      NoteLifetime();
      SyncRoundTrip();
      SyncHistoryMatrix();
      SyncRetention();
      SyncValidation();
      SyncBackups();
      PanelSnapshots();
      ImageOperations();
      Expiration();
      ConfirmedClear();
      Limits();
      ThemePresets();
      BackupAndMerge();
      LegacyImport();
      LegacyRejections();
      DamagedFiles();
      DamagedContent();
      StoredSettings();
      StaleSettingsIndex();
      NeverReuseImportedIds();
      ImportAfterConcurrentUpdate();
      MismatchedWal();
      StaleDigestIndex();
      LockedWriter();
      ThumbnailRecovery();
      InvalidUtf8();
      RepeatedCaptureRecovery();
      ExpirationBudget();
      DiskFull();
      ComponentAndCrash();
      Console.WriteLine("PASS all storage checks");
      return 0;
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine(ex.GetType().Name + " " + ex.StackTrace);
      return 1;
    }
    finally
    {
      Directory.Delete(Root, true);
    }
  }

  static void Check(bool assertion)
  {
    if (!assertion) throw new InvalidOperationException("Storage check failed.");
  }

  static void Reject<T>(Action action) where T : Exception
  {
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException("Operation should have been rejected.");
  }

  static string Temp(string name) => Path.Combine(Root, name);

  static SqliteConnection OpenFile(string path)
  {
    var options = new SqliteConnectionStringBuilder { DataSource = path, Pooling = false };
    var db = new SqliteConnection(options.ConnectionString);
    db.Open();
    return db;
  }

  static void Sql(SqliteConnection db, string sql, params (string key, object value)[] args)
  {
    using var cmd = db.CreateCommand();
    cmd.CommandText = sql;
    foreach (var (key, value) in args) cmd.Parameters.AddWithValue("@" + key, value);
    cmd.ExecuteNonQuery();
  }

  static string Hash(byte[] data)
  {
    using var sha = SHA256.Create();
    return BitConverter.ToString(sha.ComputeHash(data)).Replace("-", "").ToLowerInvariant();
  }

  static byte[] Png(int seed = 1, int width = 23, int height = 17)
  {
    using var bitmap = new Bitmap(width, height);
    bitmap.SetPixel(1, 1, Color.FromArgb(255, seed, 40, 60));
    using var buffer = new MemoryStream();
    bitmap.Save(buffer, ImageFormat.Png);
    return buffer.ToArray();
  }

  static ImagePayload Decode(byte[] png)
  {
    using var buffer = new MemoryStream(png);
    using var image = Image.FromStream(buffer, false, true);
    using var preview = new Bitmap(image, 8, 8);
    using var thumb = new MemoryStream();
    preview.Save(thumb, ImageFormat.Png);
    return new ImagePayload(png, thumb.ToArray(), image.Width, image.Height);
  }

  static void Core()
  {
    string file = Temp("核心 数据.db");
    const string content = "  \t中文\r\n  📝 \n";
    long id;
    using (var db = new ClipStore(file))
    {
      ClipItem first = db.RecordText(content, @"C:\apps\Editor.EXE", Now);
      id = first.Id;
      Check(id > 0 && first.Kind == ClipKind.Text && first.Source == "Editor");
      Check(first.ByteCount == Encoding.UTF8.GetByteCount(content));
      Check(db.TogglePin(id));
      ClipItem again = db.RecordText(content, "Other", Now + 10);
      Check(again.Pinned && again.Id == id && again.Source == "Other");
      Check(db.Count(new ClipQuery()) == 1 && db.Get(id)?.CreatedAt == Now + 10);
      Check(db.Get(id)?.Text == content && db.GetThumbnail(id) == null);
      Check(db.RecordText("   ", "", Now).Text == "   ");
      Check(db.RecordText("https://example.invalid/测试?q=1", "Browser", Now).Kind == ClipKind.Link);
      Check(db.RecordText("HTTP://example.invalid", "", Now).Kind == ClipKind.Link);
      foreach (string input in new[] { "file:///D:/x", "https://", "https://example.invalid two", "javascript:plain", "mailto:a@x" })
        Check(db.RecordText(input, "", Now).Kind == ClipKind.Text);
      db.SetSetting("theme", "light");
      db.SetSetting("theme", "dark");
      Check(db.GetSetting("missing") == null);
      Reject<KeyNotFoundException>(() => db.TogglePin(12345678));
      Check(db.Delete(new long[] { 12345678 }).Count == 0);
    }
    using (var db = new ClipStore(file))
    {
      Check(db.GetSetting("theme") == "dark" && db.Get(id)?.Text == content);
      Check(!db.TogglePin(id));
      Check(db.Count(new ClipQuery { Filter = ClipFilter.Link }) == 2);
      Check(db.Count(new ClipQuery { Filter = ClipFilter.Text }) == 7);
    }
    Console.WriteLine("PASS exact text, source, kinds, pinning, refresh, settings, reopen");
  }

  static void PagingAndFilters()
  {
    using var db = new ClipStore(Temp("pages.db"));
    var items = new List<ClipItem>();
    for (int i = 0; i < 121; i++)
    {
      var item = db.RecordText("中文第 " + i + " 个", i % 2 == 0 ? "App" : "Write", Now + i % 3);
      if (i % 7 == 0) db.TogglePin(item.Id);
      items.Add(db.Get(item.Id)!);
    }
    var query = new ClipQuery { Text = "中文" };
    Check(db.Find(query).Count == 80);
    var all = new List<ClipItem>();
    while (true)
    {
      var page = db.Find(query, 11, all.LastOrDefault());
      if (page.Count == 0) break;
      all.AddRange(page);
      Check(all.Count <= items.Count);
    }
    var expected = items.OrderByDescending(x => x.Pinned).ThenByDescending(x => x.CreatedAt).ThenByDescending(x => x.Id);
    Check(all.Select(x => x.Id).SequenceEqual(expected.Select(x => x.Id)));
    Check(db.Count(query) == items.Count && db.Count(new ClipQuery { Text = "文" }) == items.Count);
    Check(db.Count(new ClipQuery { Filter = ClipFilter.Pinned }) == items.Count(x => x.Pinned));
    var filtered = new ClipQuery { Since = Now + 2, Source = "app", Text = "中文" };
    Check(db.Count(filtered) == items.Count(x => x.Source == "App" && x.CreatedAt >= Now + 2));
    Check(db.GetSources().SequenceEqual(new[] { "App", "Write" }));
    Check(db.FindAt(query, 100).Select(x => x.Id).SequenceEqual(expected.Skip(100).Select(x => x.Id)));
    Check(db.FindAt(filtered, 4, 9).Select(x => x.Id).SequenceEqual(db.Find(filtered).Skip(4).Take(9).Select(x => x.Id)));
    Check(db.FindAt(new ClipQuery { Text = "no-hit" }, 5).Count == 0);
    Reject<ArgumentOutOfRangeException>(() => db.FindAt(query, -1));
    db.RecordText("100%  a_b  a\\b  ABC  ' OR 'x'='x", "", Now);
    foreach (string literal in new[] { "%", "_", "\\", "abc", "' OR 'x'='x" })
    {
      var match = new ClipQuery { Text = literal };
      Check(db.Count(match) == 1 && db.Find(match).Count == 1);
    }
    Check(db.Count(new ClipQuery { Text = "' OR 1=1 --" }) == 0);
    Reject<ArgumentOutOfRangeException>(() => db.Find(query, -1));
    Reject<ArgumentOutOfRangeException>(() => db.Find(query, 1001));
    long[] order = db.ReadOrder(query);
    Check(order.SequenceEqual(expected.Select(row => row.Id)));
    db.RecordText("新的中文记录", "", Now + 400);
    db.Delete(new[] { order[83] });
    db.RecordText(items[1].Text!, "Write", Now + 500);
    var slice = db.ReadPage(order, 61, 100, query.Text);
    Check(slice.Count == order.Length - 61 && slice[22] == null);
    for (int i = 0; i < slice.Count; ++i)
      if (i != 22) Check(slice[i]?.Id == order[61 + i]);
    string deep = new string('字', 550) + "🌼共同前缀A_B%新线索" + new string('尾', 900);
    var rare = new ClipQuery { Text = "a_b%新线索" };
    long deepId = db.RecordText(deep, "", Now).Id;
    string partial = db.Find(rare).Single().Text!;
    Check(partial.StartsWith("…") && partial.Contains("共同前缀A_B%新线索") && partial.Length < 330);
    Check(db.ReadPage(db.ReadOrder(rare), 0, 1, rare.Text).Single()!.Text == partial && db.Get(deepId)!.Text == deep);
    Console.WriteLine("PASS stable keyset pages, filters, escaped substrings and counts");
  }

  static void ImageOperations()
  {
    using var db = new ClipStore(Temp("image.db"));
    ImagePayload image = Decode(Png());
    ClipItem first = db.RecordImage(image, "Paint.exe", Now);
    Check(first.Png == null && first.Kind == ClipKind.Image && first.Width == 23 && first.Height == 17);
    Check(first.ByteCount == image.Png.Length && db.TogglePin(first.Id));
    var again = db.RecordImage(Decode(Png()), "Other", Now + 10);
    Check(first.Id == again.Id && again.CreatedAt == Now + 10 && again.Pinned);
    Check(db.Find(new ClipQuery { Filter = ClipFilter.Image }).Single().Png == null);
    Check(db.Get(first.Id)!.Png!.SequenceEqual(image.Png));
    Check(db.GetThumbnail(first.Id)!.SequenceEqual(image.Thumbnail));
    var deleted = db.Delete(new[] { first.Id, first.Id, 999L });
    Check(deleted.Count == 1 && db.GetThumbnail(first.Id) == null && db.Get(first.Id) == null);
    deleted[0].Png![image.Png.Length - 1] ^= 1;
    Reject<InvalidDataException>(() => db.RestoreDeleted(deleted));
    Check(db.Get(first.Id) == null);
    deleted[0].Png![image.Png.Length - 1] ^= 1;
    Check(db.RestoreDeleted(deleted) == 1);
    Check(db.Get(first.Id)!.Png!.SequenceEqual(image.Png) && db.Get(first.Id)!.Pinned);
    Check(db.GetThumbnail(first.Id)!.SequenceEqual(image.Thumbnail));
    var undo = db.Delete(new[] { first.Id });
    ClipItem newer = db.RecordImage(image, "Newer", Now + 20);
    Check(db.RestoreDeleted(undo) == 0 && db.Count(new ClipQuery()) == 1);
    var merged = db.Get(newer.Id)!;
    Check(merged.Pinned && merged.Source == "Newer" && merged.CreatedAt == Now + 20);
    Console.WriteLine("PASS PNG roundtrip, deduplication, preview isolation and undo merge");
  }

  static void Expiration()
  {
    using var db = new ClipStore(Temp("expiration.db"));
    var keep = db.RecordImage(Decode(Png()), "", Now - 3);
    db.TogglePin(keep.Id);
    var drop = db.RecordImage(Decode(Png(2)), "", Now - 1);
    db.RecordText("expired", "", Now - 2);
    var boundary = db.RecordText("boundary", "", Now);
    Check(db.CountExpired(Now) == 2 && db.Expire(Now, 1) == 1);
    Check(db.CountExpired(Now) == 1 && db.Expire(Now) == 1 && db.Expire(Now) == 0);
    Check(db.GetThumbnail(drop.Id) == null && db.Get(boundary.Id) != null);
    Check(db.ClearUnpinned() == 1 && db.Get(keep.Id)!.Pinned);
    db.Maintain();
    Check(db.GetThumbnail(keep.Id) != null);
    Console.WriteLine("PASS expiration boundary, batch limit, cascade, clear and maintenance");
  }

  static void ConfirmedClear()
  {
    string file = Temp("planned-clear.db");
    using var db = new ClipStore(file);
    var pin = db.RecordText("pinned", "Editor", Now);
    db.TogglePin(pin.Id);
    var text = db.RecordText("ordinary", "Editor", Now);
    var image = db.RecordImage(Decode(Png()), "Paint", Now);
    var plan = db.PlanClearUnpinned();
    Check(plan.Count == 2);
    db.RecordText("after dialog opened", "Browser", Now + 1);
    Reject<InvalidOperationException>(() => db.ClearUnpinned(plan));
    Check(db.Count(new ClipQuery()) == 4);

    // 仅比数量会误删刷新后的同一条，或漏掉置顶交换。
    plan = db.PlanClearUnpinned();
    db.RecordText("ordinary", "New", Now + 2);
    Reject<InvalidOperationException>(() => db.ClearUnpinned(plan));
    plan = db.PlanClearUnpinned();
    db.TogglePin(pin.Id);
    db.TogglePin(text.Id);
    Reject<InvalidOperationException>(() => db.ClearUnpinned(plan));

    // 另一连接更新同一行，不改变本连接的 total_changes，也不改变行数。
    plan = db.PlanClearUnpinned();
    using (var another = new ClipStore(file))
    {
      Reject<InvalidOperationException>(() => another.ClearUnpinned(plan));
      another.RecordText("pinned", "Other", Now + 3);
    }
    Reject<InvalidOperationException>(() => db.ClearUnpinned(plan));
    Check(db.Count(new ClipQuery()) == 4 && db.Get(pin.Id)!.Source == "Other");
    using (var other = new ClipStore(Temp("different-store.db")))
    {
      other.RecordText("unrelated", "", Now);
      Reject<InvalidOperationException>(() => other.ClearUnpinned(plan));
      Check(other.Count(new ClipQuery()) == 1);
    }

    plan = db.PlanClearUnpinned();
    Check(plan.Count == 3 && db.ClearUnpinned(plan) == 3);
    Check(db.Count(new ClipQuery()) == 1 && db.Get(text.Id)!.Pinned && db.GetThumbnail(image.Id) == null);
    Reject<InvalidOperationException>(() => db.ClearUnpinned(plan));
    Check(db.ClearUnpinned(db.PlanClearUnpinned()) == 0);
    Console.WriteLine("PASS clear confirmation rejects changed history and other connections, including same-count updates");
  }

  static void Limits()
  {
    using var db = new ClipStore(Temp("limits.db"));
    foreach (string invalid in new[] { "", "\0", "\ud800", "a\udc00", new string('x', 1_048_577) })
      Reject<ArgumentException>(() => db.RecordText(invalid, "", Now));
    string large = new string('文', 1_048_576);
    var item = db.RecordText(large, new string('a', 200), Now);
    Check(item.Source.Length == 160 && db.Get(item.Id)!.Text == large);
    Check(db.Find(new ClipQuery()).Single().Text!.Length == 320);
    Reject<ArgumentException>(() => db.RestoreDeleted(db.Find(new ClipQuery())));
    Check(db.Count(new ClipQuery { Text = large.Substring(0, 50000) }) == 1);
    Reject<ArgumentOutOfRangeException>(() => db.RecordText("time", "", -1));
    Reject<ArgumentException>(() => db.SetSetting("a", new string('x', 4097)));
    Reject<ArgumentException>(() => db.SetSetting("theme", "auto"));
    Reject<ArgumentException>(() => db.SetSetting("retention_days", "0"));
    db.SetSetting("theme", "system");
    db.SetSetting("retention_days", "1");
    ImagePayload image = Decode(Png());
    Reject<InvalidDataException>(() => db.RecordImage(new ImagePayload(Png(), image.Thumbnail, 22, 17), "", Now));
    Reject<InvalidDataException>(() => db.RecordImage(new ImagePayload(Png(), Png(1,257,8), 23, 17), "", Now));
    Reject<InvalidDataException>(() => db.RecordImage(new ImagePayload(new byte[3], image.Thumbnail, 1, 1), "", Now));
    Reject<InvalidDataException>(() => db.RecordImage(new ImagePayload(Png(), new byte[524289], 23, 17), "", Now));
    Check(db.Count(new ClipQuery()) == 1);
    Console.WriteLine("PASS text, search, source, setting and image bounds");
  }
}
