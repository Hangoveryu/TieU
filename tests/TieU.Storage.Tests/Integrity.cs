using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using TieU.Storage;

namespace TieU.Storage.Tests;

internal static partial class Program
{
  static void ThumbnailRecovery()
  {
    string file = Temp("thumbnails.db");
    string damagedArchive = Temp("thumbnails-export.db");
    string repaired = Temp("thumbnails-repaired.db");
    var first = Decode(Png(30));
    var second = Decode(Png(31));
    using (var store = new ClipStore(file))
    {
      store.RecordText("unaffected", "", Now);
      store.TogglePin(store.RecordImage(first, "editor", Now - 1).Id);
      store.RecordImage(second, "", Now - 2);
      store.Backup(damagedArchive);
    }
    byte[] badCrc = (byte[])second.Thumbnail.Clone();
    badCrc[29] ^= 1;
    foreach (string path in new[] { file, damagedArchive })
    {
      using var edit = OpenFile(path);
      Sql(edit, "UPDATE image_data SET thumb=x'00' WHERE clip_id=2; UPDATE image_data SET thumb=@bad WHERE clip_id=3",
        ("bad", badCrc));
    }
    string archiveHash = Hash(File.ReadAllBytes(damagedArchive));
    int calls = 0;
    ImagePayload Rebuild(byte[] png) { calls++; return Decode(png); }
    void Verify(ClipStore store)
    {
      Check(store.Count(new ClipQuery()) == 3 && store.Get(1)?.Text == "unaffected");
      var item = store.Get(2)!;
      Check(item.Pinned && item.CreatedAt == Now - 1 && item.Source == "editor" && item.Png!.SequenceEqual(first.Png));
      Check(store.Get(3)!.Png!.SequenceEqual(second.Png));
      Check(store.GetThumbnail(2)!.SequenceEqual(first.Thumbnail) && store.GetThumbnail(3)!.SequenceEqual(second.Thumbnail));
    }
    using (var store = new ClipStore(Temp("fresh.db")))
    {
      var imported = store.Import(damagedArchive, Temp("fresh-before.db"), Rebuild);
      Check(imported.Images == 2 && calls == 2);
      Verify(store);
    }
    Check(Hash(File.ReadAllBytes(damagedArchive)) == archiveHash);

    // 没有可信的解码器，或解码器更换了原图、给出坏预览时，保留当前记录，拒绝发布有损备份。
    foreach (var rebuild in new Func<byte[], ImagePayload>?[]
    {
      null, _ => second, png => new ImagePayload(png, badCrc, first.Width, first.Height),
      png => new ImagePayload(png, first.Thumbnail, first.Width + 1, first.Height),
      png => new ImagePayload(png, new byte[512 * 1024 + 1], first.Width, first.Height)
    })
    {
      using var store = new ClipStore(file, rebuild);
      Reject<InvalidDataException>(() => store.Delete(new long[] { 1, 2 }));
      Reject<InvalidDataException>(() => store.Backup(repaired));
      Check(!File.Exists(repaired) && store.Get(1)?.Text == "unaffected" && store.Count(new ClipQuery()) == 3);
    }
    using (var store = new ClipStore(file, Rebuild))
    {
      calls = 0;
      store.Backup(repaired);
      Check(calls == 2 && !File.Exists(repaired + "-wal") && !File.Exists(repaired + "-journal"));
      Reject<InvalidDataException>(() => store.GetThumbnail(2));
      Check(store.Get(2)!.Png!.SequenceEqual(first.Png) && store.GetThumbnail(3)!.SequenceEqual(badCrc));
      var deleted = store.Delete(new long[] { 2, 3 });
      Check(calls == 4 && store.Count(new ClipQuery()) == 1);
      Check(store.RestoreDeleted(deleted) == 2);
      Verify(store);
      store.Backup(Temp("healthy-no-rebuild.db"));
      Check(calls == 4);
    }
    string mergeTarget = Temp("local-thumbnail-damage.db");
    File.Copy(damagedArchive, mergeTarget);
    using (var store = new ClipStore(mergeTarget, Rebuild))
    {
      var result = store.Import(repaired, Temp("before-merge-thumbs.db"), Rebuild);
      Check(result.Merged == 3 && result.Added == 0);
      Verify(store);
    }
    using (var store = new ClipStore(repaired)) Verify(store);
    Check(!Directory.EnumerateFiles(Root, ".tieu-*").Any());
    Console.WriteLine("PASS damaged thumbnails regenerated on import, standalone backup and undo, failed recovery stays atomic");
  }

  static void RepeatedCaptureRecovery()
  {
    string file = Temp("recapture.db");
    const string text = "原件😀\r\n\tCafe\u0301 ";
    var original = Decode(Png(42));
    var other = Decode(Png(43));
    using (var store = new ClipStore(file))
    {
      store.TogglePin(store.RecordText(text, "a", Now - 1).Id);
      store.TogglePin(store.RecordImage(original, "a", Now - 1).Id);
      store.RecordImage(other, "a", Now - 1);
    }
    using (var edit = OpenFile(file))
      Sql(edit, """
        UPDATE clips SET content='damaged' WHERE id=1;
        UPDATE image_data SET png=@other,thumb=x'00' WHERE clip_id=2;
        DELETE FROM image_data WHERE clip_id=3
        """, ("other", other.Png));
    int calls = 0;
    using (var store = new ClipStore(file, png => { calls++; return Decode(png); }))
    {
      for (int i = 1; i <= 3; i++) Reject<InvalidDataException>(() => store.Get(i));
      Reject<InvalidDataException>(() => store.Delete(new long[] { 2 }));
      Check(calls == 0);
      Check(store.RecordText(text, "b", Now).Id == 1 && store.Get(1)!.Text == text);
      Check(store.RecordImage(original, "b", Now).Id == 2 && store.Get(2)!.Png!.SequenceEqual(original.Png));
      Check(store.RecordImage(other, "b", Now).Id == 3 && store.Get(3)!.Png!.SequenceEqual(other.Png));
      Check(store.Count(new ClipQuery()) == 3 && store.Get(1)!.Pinned && store.Get(2)!.Pinned);
      Check(store.Find(new ClipQuery()).All(item => item.Source == "b" && item.CreatedAt == Now));
      byte[] damaged = (byte[])original.Thumbnail.Clone();
      damaged[29] ^= 1;
      var invalid = new ImagePayload(original.Png, damaged, original.Width, original.Height);
      Reject<InvalidDataException>(() => store.RecordImage(invalid, "ignored", Now + 1));
      Check(store.GetThumbnail(2)!.SequenceEqual(original.Thumbnail) && store.Get(2)!.Source == "b");
      store.Backup(Temp("recapture-repaired.db"));
    }
    using (var edit = OpenFile(file))
      Sql(edit, "UPDATE clips SET byte_count=byte_count+1 WHERE id=1; UPDATE clips SET width=width+1 WHERE id=2");
    using (var store = new ClipStore(file))
    {
      Reject<InvalidDataException>(() => store.RecordText(text, "ignored", Now + 10));
      Reject<InvalidDataException>(() => store.RecordImage(original, "ignored", Now + 10));
      Check(store.Find(new ClipQuery()).All(item => item.Source == "b" && item.CreatedAt == Now));
    }
    // 撤销相同摘要的记录不代表用户同意更改本机冲突的原件。第二个冲突须撤回第一个合并。
    string conflict = Temp("undo-conflict.db");
    IReadOnlyList<ClipItem> undo;
    using (var store = new ClipStore(conflict))
    {
      store.TogglePin(store.RecordText(text, "old", Now - 1).Id);
      store.TogglePin(store.RecordImage(original, "old", Now - 1).Id);
      undo = store.Delete(new long[] { 1, 2 });
      store.RecordText(text, "new", Now);
      store.RecordImage(original, "new", Now);
    }
    using (var edit = OpenFile(conflict)) Sql(edit, "UPDATE image_data SET png=@conflict", ("conflict", other.Png));
    using (var store = new ClipStore(conflict))
    {
      Reject<InvalidDataException>(() => store.RestoreDeleted(undo));
      Check(store.Find(new ClipQuery()).All(row => !row.Pinned && row.Source == "new"));
    }
    using (var edit = OpenFile(conflict)) Sql(edit, "UPDATE clips SET kind=1 WHERE id=3");
    using (var store = new ClipStore(conflict))
    {
      Reject<InvalidDataException>(() => store.Delete(new long[] { 3 }));
      Reject<InvalidDataException>(() => store.RecordText(text, "new", Now + 1));
      Check(store.Count(new ClipQuery()) == 2);
    }
    Console.WriteLine("PASS trusted recopy repairs text, changed and missing PNGs, inconsistent metadata rejected");
  }

  static void InvalidUtf8()
  {
    string path = Temp("invalid-utf8.db");
    using (var store = new ClipStore(path))
    {
      store.RecordText("healthy", "source", Now);
      store.RecordText("\ufffd", "source", Now);
      store.RecordText("bad-source", "source", Now);
    }
    // 残缺的 UTF-8 不能经由替换字符混入撤销快照。使用 CAST 模拟库内原始字节异常。
    using (var edit = OpenFile(path))
      Sql(edit, "UPDATE clips SET content=CAST(x'ff' AS TEXT) WHERE id=2; UPDATE clips SET source=CAST(x'ff' AS TEXT) WHERE id=3");
    using var db = new ClipStore(path);
    foreach (int id in new[] { 2, 3 })
    {
      Reject<InvalidDataException>(() => db.Get(id));
      Reject<InvalidDataException>(() => db.Delete(new long[] { 1, id }));
      Check(db.Count(new ClipQuery()) == 3 && db.Get(1)!.Text == "healthy");
    }
    Reject<InvalidDataException>(() => db.Backup(Temp("invalid-utf8-copy.db")));
    Check(db.RecordText("\ufffd", "copy", Now + 1).Id == 2 && db.Get(2)!.Text == "\ufffd");
    Check(db.RecordText("bad-source", "copy", Now + 1).Id == 3 && db.Get(3)!.Source == "copy");
    Console.WriteLine("PASS malformed UTF-8 in content or source rejected, actual replacement character preserved");
  }

  static void ExpirationBudget()
  {
    using var store = new ClipStore(Temp("cleanup-budget.db"));
    var pin = store.RecordText("keep", "", Now - 20);
    store.TogglePin(pin.Id);
    for (int i = 0; i < 6; i++) store.RecordText(new string((char)('a' + i), 1024 * 1024), "", Now - 10 + i);
    Check(store.Expire(Now, 128) == 4 && store.CountExpired(Now) == 2);
    Check(store.Get(2) == null && store.Get(6) != null && store.Expire(Now, 128) == 2);

    // 可独立解码的高熵 PNG，单个原件就大于预算。应单独处理，不能卡住后面的记录。
    using var frame = new Bitmap(1100, 1024, PixelFormat.Format32bppArgb);
    var area = frame.LockBits(new Rectangle(0, 0, frame.Width, frame.Height), ImageLockMode.WriteOnly, frame.PixelFormat);
    try
    {
      var pixels = new byte[frame.Width * frame.Height * 4];
      new Random(17).NextBytes(pixels);
      Marshal.Copy(pixels, 0, area.Scan0, pixels.Length);
    }
    finally { frame.UnlockBits(area); }
    using var output = new MemoryStream();
    frame.Save(output, ImageFormat.Png);
    Check(output.Length > 4 * 1024 * 1024);
    var image = Decode(output.ToArray());
    var big = store.RecordImage(image, "", Now - 3);
    store.Maintain();
    Check(store.RecordImage(image, "repeat", Now - 2).Id == big.Id);
    Check(new FileInfo(Temp("cleanup-budget.db-wal")).Length < 1024 * 1024);
    store.RecordText("later", "", Now - 1);
    Check(store.Expire(Now, 128) == 1 && store.Get(big.Id) == null && store.CountExpired(Now) == 1);
    Check(store.Expire(Now, 128) == 1 && store.Expire(Now, 128) == 0 && store.Get(pin.Id)!.Pinned);
    Console.WriteLine("PASS expiration byte and row limits, one oversized original makes progress, pinned item retained");
  }
}
