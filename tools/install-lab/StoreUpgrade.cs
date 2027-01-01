// Compiled twice against each package's own net48 storage assembly with inbox csc.
using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using TieU.Storage;

static class StoreUpgrade
{
  const long Epoch = 1800000000000;
  const string Link = "https://example.invalid/preview";

  static void Require(bool ok, string step)
  {
    if (!ok) throw new InvalidDataException(step);
  }

  static byte[] Picture()
  {
    using (var bitmap = new Bitmap(8, 8))
    using (var buffer = new MemoryStream())
    {
      bitmap.SetPixel(2, 3, Color.SteelBlue);
      bitmap.Save(buffer, ImageFormat.Png);
      return buffer.ToArray();
    }
  }

  static void Verify(ClipStore db, bool received)
  {
    Require(db.ReadOrder(new ClipQuery()).SequenceEqual(received ?
      new long[] { 1, 2, 4, 3 } : new long[] { 1, 2, 3 }), "order");
    var row = db.Get(1);
    Require(row.Text == "合成记录" && row.Note == "原备注" && row.Pinned && row.CreatedAt == Epoch, "note");
    Require(db.Get(2).Kind == ClipKind.Link && db.Get(2).Text == Link && db.CountPinned() == 2, "link");
    Require(db.Get(3).Png.SequenceEqual(Picture()) && db.GetThumbnail(3).SequenceEqual(Picture()), "image");
    Require(db.GetSetting("theme") == "dark" && db.GetSetting("theme_preset") == "pine", "settings");
    if (received) Require(db.Get(4).Source == "手机" && db.Get(4).Text == "来自测试端", "inbound");
  }

  static int Main()
  {
    try
    {
      var lab = Directory.GetParent(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'));
      Require(lab.Name.StartsWith("tieu-versions-") && File.Exists(Path.Combine(lab.FullName, "lab.flag")), "lab");
      string path = Path.Combine(lab.FullName, "sample.db");
      string backup = Path.Combine(lab.FullName, "backup.db");
#if PREVIOUS
      if (!File.Exists(path))
      {
        using (var db = new ClipStore(path))
        {
          db.RecordText("合成记录", "Lab", Epoch);
          db.RecordText(Link, "Lab", Epoch + 1);
          db.RecordImage(new ImagePayload(Picture(), Picture(), 8, 8), "Lab", Epoch + 2);
          Require(db.TogglePin(1) && db.TogglePin(2) && db.MovePinned(1, 2, false), "pin");
          Require(db.SetNote(1, "原备注"), "note setup");
          db.SetSetting("theme", "dark");
          db.SetSetting("theme_preset", "pine");
          Verify(db, false);
        }
      }
      else
      {
        foreach (var file in new[] { path, backup })
        using (var db = new ClipStore(file))
        {
          Verify(db, true);
          db.RecordText("回退后写入", "Lab", Epoch + 4);
          Require(db.Count(new ClipQuery()) == 5, "rollback write");
        }
      }
#else
      Func<string, string, bool> allow = (body, origin) => true;
      using (var db = new ClipStore(path))
      {
        Verify(db, false);
        Require(!db.SyncActive && db.SyncCursor == 0, "opt in required");
        db.BeginSync(true, allow);
        var page = db.ReadSync(0, allow);
        Require(page.Count == 2 && page.All(r => r.Historical), "only text and link queued");
        Require(db.MergeSync(new[] { new SyncText(1, Epoch + 3, "来自测试端", false) }, allow) == 1, "receive");
        Verify(db, true);
        db.Backup(backup);
        Require(db.SyncActive && db.SyncCursor == 1 && db.ReadSync(0, allow).Count == 2, "live state");
        db.ForgetSync();
      }
      foreach (var file in new[] { path, backup })
      using (var db = new ClipStore(file))
      {
        Verify(db, true);
        Require(!db.SyncActive && db.SyncCursor == 0 && db.ReadSync(0, allow).Count == 0, "no sync");
      }
#endif
      return 0;
    }
    catch (Exception error)
    {
      Console.Error.WriteLine(error.GetType().Name + " " + error.StackTrace);
      return 1;
    }
  }
}
