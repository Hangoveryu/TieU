using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using TieU.Storage;

namespace TieU.Storage.Tests;

internal static partial class Program
{
  const string LegacyImage = "1750000000000.png";

  static string Legacy(string folder)
  {
    string directory = Temp(folder);
    string originalDir = Path.Combine(directory, "images", "originals");
    Directory.CreateDirectory(originalDir);
    string path = Path.Combine(directory, "clipboard.db");
    byte[] png = Png();
    File.WriteAllBytes(Path.Combine(originalDir, LegacyImage), png);
    using var db = OpenFile(path);
    Sql(db, """
      CREATE TABLE IF NOT EXISTS clips (
        id INTEGER PRIMARY KEY AUTOINCREMENT, type TEXT NOT NULL, content TEXT, image_path TEXT,
        thumb_path TEXT, content_hash TEXT, created_at INTEGER NOT NULL, pinned INTEGER DEFAULT 0
      );
      CREATE INDEX IF NOT EXISTS idx_clips_created_at ON clips(created_at DESC);
      CREATE INDEX IF NOT EXISTS idx_clips_pinned ON clips(pinned);
      CREATE INDEX IF NOT EXISTS idx_clips_type ON clips(type);
      CREATE TABLE IF NOT EXISTS settings(key TEXT PRIMARY KEY,value TEXT NOT NULL);
      INSERT INTO settings VALUES('theme','dark'),('retention_days','3'),('shortcut','not-imported'),
        ('autostart','true'),('has_launched','1'),('other','ignored');
      INSERT INTO clips VALUES(1,'text',@text,NULL,NULL,@textHash,@now,0);
      INSERT INTO clips VALUES(2,'image',NULL,@original,@thumb,@imageHash,@now-10,1);
      INSERT INTO clips VALUES(3,'text',@text,NULL,NULL,@textHash,@now-20,1);
      INSERT INTO clips VALUES(4,'text',@link,NULL,NULL,@linkHash,@now-50,0)
      """,
      ("text", "  旧文字\n"), ("textHash", Hash(Encoding.UTF8.GetBytes("  旧文字\n"))),
      ("original", @"Q:\Old computer\images\originals\" + LegacyImage),
      ("thumb", @"Q:\Old computer\images\thumbs\" + LegacyImage), ("imageHash", Hash(png)),
      ("link", "https://example.invalid/"), ("linkHash", Hash(Encoding.UTF8.GetBytes("https://example.invalid/"))),
      ("now", Now));
    return path;
  }

  static void ThemePresets()
  {
    const string key = "theme_preset";
    string path = Temp("themes.db");
    string backup = Temp("themes-backup.db");
    string old = Temp("themes-v2.0.db");
    using (var local = new ClipStore(path))
    {
      local.SetSetting("theme", "dark");
      local.RecordText("unchanged", "", Now);
      local.Backup(old);
      Check(local.GetSetting(key) == null);
      foreach (string preset in new[] { "sky", "ink", "wheat", "pine", "polar", "peach" })
      {
        local.SetSetting(key, preset);
        Check(local.GetSetting(key) == preset && local.GetSetting("theme") == "dark");
      }
      foreach (string invalid in new[] { "", "dark", "SKY", "sky ", "unknown" })
        Reject<ArgumentException>(() => local.SetSetting(key, invalid));
      Check(local.GetSetting(key) == "peach" && local.Get(1)?.Text == "unchanged");
      local.Backup(backup);
    }
    using (var reopened = new ClipStore(path))
    {
      Check(reopened.GetSetting(key) == "peach");
      reopened.SetSetting(key, "sky");
      Check(reopened.Import(backup, Temp("themes-before.db"), Decode).Settings == 0);
      Check(reopened.GetSetting(key) == "sky");
    }
    using (var prior = new ClipStore(Temp("themes-prior.db")))
    {
      Check(prior.Import(old, Temp("themes-old-before.db"), Decode).Settings == 1);
      Check(prior.GetSetting(key) == null && prior.GetSetting("theme") == "dark");
      prior.SetSetting("theme", "system");
      Check(prior.Import(backup, Temp("themes-fill-before.db"), Decode).Settings == 1);
      Check(prior.GetSetting(key) == "peach" && prior.GetSetting("theme") == "system");
    }
    using (var invalid = OpenFile(backup))
      Sql(invalid, "UPDATE settings SET value='unsupported' WHERE key='theme_preset'");
    using (var clean = new ClipStore(Temp("themes-clean.db")))
    {
      Check(clean.Import(backup, Temp("themes-clean-before.db"), Decode).Settings == 1);
      Check(clean.GetSetting(key) == null && clean.GetSetting("theme") == "dark");
    }
    Console.WriteLine("PASS six theme presets, independent mode, reopen, previous backup and local selection");
  }

  static void BackupAndMerge()
  {
    string exported = Temp("backup.db");
    string before = Temp("pre-import.db");
    using var source = new ClipStore(Temp("source.db"));
    var text = source.RecordText("shared", "Old", Now);
    source.TogglePin(text.Id);
    var image = source.RecordImage(Decode(Png()), "Paint", Now + 8);
    source.RecordText("only in backup", "Old", Now + 12);
    source.SetSetting("theme", "light");
    source.SetSetting("retention_days", "3");
    source.SetSetting("autostart", "true");
    source.SetSetting("private", "local");
    source.Backup(exported);
    string immutable = Hash(File.ReadAllBytes(exported));
    Check(!File.Exists(exported + "-wal") && !File.Exists(exported + "-shm"));
    Reject<IOException>(() => source.Backup(exported));
    Reject<IOException>(() => source.Backup(Temp("source.db")));
    source.RecordText("later", "", Now + 13);
    string destination = Temp("destination.db");
    using var target = new ClipStore(destination);
    var local = target.RecordText("shared", "New", Now + 100);
    target.RecordText("existing id 2", "", Now);
    target.SetSetting("theme", "dark");
    Reject<ArgumentException>(() => target.Import(destination, before, Decode));
    Reject<IOException>(() => target.Import(exported, exported, Decode));
    Check(target.Count(new ClipQuery()) == 2);
    var result = target.Import(exported, before, Decode);
    Check(!result.IsLegacy && result.Added == 2 && result.Merged == 1 && result.Images == 1 && result.Settings == 0);
    Check(target.Count(new ClipQuery()) == 4 && target.Get(local.Id)!.Pinned);
    Check(target.Get(local.Id)!.Source == "New" && target.Get(local.Id)!.CreatedAt == Now + 100);
    Check(target.Get(image.Id)!.Text == "existing id 2");
    Check(target.GetSetting("theme") == "dark" && target.GetSetting("retention_days") == null);
    Check(target.GetSetting("autostart") == null && target.GetSetting("private") == null);
    Check(target.Count(new ClipQuery { Text = "later" }) == 0);
    var item = target.Find(new ClipQuery { Filter = ClipFilter.Image }).Single();
    Check(target.Get(item.Id)!.Png!.SequenceEqual(Png()));
    Check(target.Import(exported, Temp("repeat.db"), Decode).Merged == 3);
    Check(target.Count(new ClipQuery()) == 4 && Hash(File.ReadAllBytes(exported)) == immutable);
    using (var original = new ClipStore(before))
      Check(original.Count(new ClipQuery()) == 2 && !original.Get(local.Id)!.Pinned);
    using (var empty = new ClipStore(Temp("explicit-keep.db")))
    {
      empty.SetSetting("retention_days", "5");
      Check(empty.Import(exported, Temp("explicit-before.db"), Decode).Settings == 1);
      Check(empty.GetSetting("retention_days") == "5" && empty.GetSetting("theme") == "light");
    }
    foreach (string days in new[] { "7", "15", "30" })
    {
      source.SetSetting("retention_days", days);
      string backup = Temp("long-" + days + ".db");
      source.Backup(backup);
      using var clean = new ClipStore(Temp("long-target-" + days + ".db"));
      clean.Import(backup, Temp("long-before-" + days + ".db"), Decode);
      Check(clean.GetSetting("retention_days") == days);
    }

    string modified = Temp("bad-digest.db");
    File.Copy(exported, modified);
    using (var invalid = OpenFile(modified)) Sql(invalid, "UPDATE clips SET digest=zeroblob(32) WHERE id=3");
    Reject<InvalidDataException>(() => target.Import(modified, Temp("pre-error.db"), Decode));
    Check(target.Count(new ClipQuery()) == 4);
    Console.WriteLine("PASS verified standalone backup, WAL writes, no overwrite, merge, settings whitelist and v2 digest");
  }

  static void LegacyImport()
  {
    string old = Legacy("legacy");
    string png = Path.Combine(Temp("legacy"), "images", "originals", LegacyImage);
    var before = (hash: Hash(File.ReadAllBytes(old)), time: File.GetLastWriteTimeUtc(old), image: Hash(File.ReadAllBytes(png)));
    using var target = new ClipStore(Temp("migrated.db"));
    ImportResult result;
    var oldAttributes = File.GetAttributes(old);
    var pngAttributes = File.GetAttributes(png);
    try
    {
      File.SetAttributes(old, oldAttributes | FileAttributes.ReadOnly);
      File.SetAttributes(png, pngAttributes | FileAttributes.ReadOnly);
      result = target.Import(old, Temp("before-legacy.db"), Decode);
      Check(File.GetAttributes(old).HasFlag(FileAttributes.ReadOnly));
      Check(File.GetAttributes(png).HasFlag(FileAttributes.ReadOnly));
    }
    finally
    {
      File.SetAttributes(old, oldAttributes);
      File.SetAttributes(png, pngAttributes);
    }
    Check(result.IsLegacy && result.Added == 3 && result.Merged == 1 && result.Images == 1 && result.Settings == 2);
    Check(target.Count(new ClipQuery()) == 3 && target.Get(1)!.Text == "  旧文字\n");
    Check(target.Get(1)!.Pinned && target.Get(1)!.CreatedAt == Now && target.Get(4)!.Kind == ClipKind.Link);
    Check(target.Get(2)!.Png!.SequenceEqual(File.ReadAllBytes(png)) && target.Get(2)!.Pinned);
    Check(target.GetThumbnail(2)!.SequenceEqual(Decode(Png()).Thumbnail));
    Check(target.GetSetting("retention_days") == "3" && target.GetSetting("theme") == "dark");
    Check(target.GetSetting("autostart") == null && target.GetSetting("shortcut") == null && target.GetSetting("other") == null);
    Check(target.GetSources().Count == 0);
    Check(before.hash == Hash(File.ReadAllBytes(old)) && before.time == File.GetLastWriteTimeUtc(old));
    Check(before.image == Hash(File.ReadAllBytes(png)));
    Check(Directory.GetFiles(Temp("legacy"), "*", SearchOption.AllDirectories).Length == 2);
    string unusual = Legacy("legacy-high-id");
    using (var plain = OpenFile(unusual)) Sql(plain, """
      UPDATE clips SET id=9223372036854775806 WHERE id=4;
      INSERT INTO settings VALUES('theme_preset','pine');
      UPDATE settings SET value='unsupported' WHERE key IN ('retention_days','theme')
      """);
    using (var safe = new ClipStore(Temp("safe-ids.db")))
    {
      var imported = safe.Import(unusual, Temp("safe-ids-before.db"), Decode);
      Check(imported.Added == 3 && imported.Settings == 0 && safe.GetSetting("theme_preset") == null);
      Check(safe.RecordText("next", "", Now).Id == 4);
      Check(safe.RecordText("after", "", Now).Id == 5);
    }
    Console.WriteLine("PASS read-only portable 1.x import, original PNG, old IDs, thumbnails and duplicate pins");
  }

  static void LegacyRejections()
  {
    string old = Legacy("invalid");
    string png = Path.Combine(Temp("invalid"), "images", "originals", LegacyImage);
    using var target = new ClipStore(Temp("local.db"));
    ClipItem keep = target.RecordText("survives", "Local", Now);
    void Unchanged()
    {
      Check(target.Count(new ClipQuery()) == 1 && target.Get(keep.Id)!.Text == "survives");
      Check(target.GetSetting("theme") == null);
    }
    int pass = 0;
    string tooLong = Legacy("legacy-long");
    using (var plain = OpenFile(tooLong))
      Sql(plain, "UPDATE clips SET content=replace(hex(zeroblob(524289)),'0','x') WHERE type='text'");
    Reject<LegacyTextLimitException>(() => target.Import(tooLong, Temp("pre-long.db"), Decode));
    using (var saved = new ClipStore(Temp("pre-long.db"))) Check(saved.Get(keep.Id)!.Text == "survives");
    Unchanged();
    void Invalid()
    {
      string copy = Temp("before-failure-" + (++pass) + ".db");
      Reject<InvalidDataException>(() => target.Import(old, copy, Decode));
      Check(File.Exists(copy));
      Unchanged();
    }
    foreach (string bad in new[] {
      @"C:\outside\123.png", @"..\images\originals\" + LegacyImage, @"\\host\images\originals\" + LegacyImage,
      "https://example.invalid/images/originals/" + LegacyImage, @"images\originals\file.png",
      @"images\originals\123.png:stream", @"images\originals\..\originals\" + LegacyImage })
    {
      using (var db = OpenFile(old)) Sql(db, "UPDATE clips SET image_path=@p WHERE id=2", ("p", bad));
      Invalid();
    }
    using (var db = OpenFile(old)) Sql(db, "UPDATE clips SET image_path=@p WHERE id=2", ("p", @"images\originals\" + LegacyImage));
    Reject<InvalidDataException>(() => target.Import(old, Temp("malformed-decoder.db"), _ => Decode(Png(3))));
    Unchanged();
    File.WriteAllBytes(png, Png(4));
    Invalid();
    File.WriteAllBytes(png, Png());
    using (var db = OpenFile(old)) Sql(db, "UPDATE clips SET content=CAST(x'ff' AS TEXT) WHERE id=4");
    Invalid();
    using (var db = OpenFile(old)) Sql(db, "UPDATE clips SET content='https://example.invalid/' WHERE id=4");
    File.Delete(png);
    Reject<FileNotFoundException>(() => target.Import(old, Temp("missing-file.db"), Decode));
    Unchanged();
    string external = Temp("outside-image.png");
    File.WriteAllBytes(external, Png());
    Check(CreateHardLinkW(png, external, IntPtr.Zero));
    Invalid();
    Check(File.Exists(external));
    using (var db = OpenFile(old)) Sql(db, "CREATE TRIGGER unwanted AFTER INSERT ON clips BEGIN SELECT 1; END");
    Reject<InvalidDataException>(() => target.Import(old, Temp("trigger.db"), Decode));
    Unchanged();
    using (var db = OpenFile(old)) Sql(db, """
      DROP TRIGGER unwanted;
      ALTER TABLE clips ADD COLUMN extra TEXT GENERATED ALWAYS AS (content) VIRTUAL
      """);
    Reject<InvalidDataException>(() => target.Import(old, Temp("generated.db"), Decode));
    Unchanged();
    Console.WriteLine("PASS rollback on missing, redirected, malformed, mismatched or re-encoded legacy content");
  }

  [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
  static extern bool CreateHardLinkW(string newName, string existingName, IntPtr attributes);
}
