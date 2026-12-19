using System;
using System.Collections.Generic;
using System.Linq;
using TieU.Storage;

namespace TieU.Storage.Tests;

internal static partial class Program
{
  static void PinOrder()
  {
    string file = Temp("custom-order.db");
    string backup = Temp("custom-order-backup.db");
    var all = new ClipQuery();
    var pins = new ClipQuery { Filter = ClipFilter.Pinned };
    long[] order = { 1, 4, 2, 3, 6, 5 };
    using (var db = new ClipStore(file))
    {
      for (int i = 1; i <= 6; ++i)
      {
        long id = db.RecordText("条目" + i, i % 2 == 0 ? "a" : "b", Now + i).Id;
        if (i <= 4) db.TogglePin(id);
      }
      Check(!db.MovePinned(1, 1, true) && !db.MovePinned(4, 3, false));
      Check(!db.MovePinned(4, 5, true) && !db.MovePinned(5, 4, true) && !db.MovePinned(9, 4, false));
      Check(db.MovePinned(1, 4, false) && db.MovePinned(3, 2, true));
      Check(db.ReadOrder(all).SequenceEqual(order));
      Check(db.ReadOrder(pins).SequenceEqual(order.Take(4)));
      Check(db.Find(all).All(x => x.CreatedAt == Now + x.Id));
      Check(db.RecordText("条目3", "b", Now + 30).Id == 3 && db.ReadOrder(all).SequenceEqual(order));
      var filtered = new ClipQuery { Text = "条", Source = "B" };
      Check(db.ReadOrder(filtered).SequenceEqual(new long[] { 1, 3, 5 }));
      Check(db.FindAt(filtered, 1).Select(x => x.Id).SequenceEqual(new long[] { 3, 5 }));
      Check(db.FindAt(filtered, 2).Single().Id == 5);
      Check(db.FindAt(filtered, 3).Count == 0);
      for (int size = 1; size <= order.Length; ++size)
      {
        var page = new List<ClipItem>();
        for (int start = 0; start < order.Length; start += size)
        {
          var expected = order.Skip(start).Take(size);
          var next = db.Find(all, size, page.LastOrDefault());
          Check(next.Select(x => x.Id).SequenceEqual(expected));
          Check(db.FindAt(all, start, size).Select(x => x.Id).SequenceEqual(expected));
          page.AddRange(next);
        }
        Check(db.Find(all, size, page.Last()).Count == 0);
      }
      var snapshot = db.ReadPanel(all, 2);
      Check(snapshot.first.Select(x => x.Id).SequenceEqual(order.Take(3)));
      var removed = db.Delete(new long[] { 4 });
      Check(db.Find(all, 4, snapshot.first[1]).Select(x => x.Id).SequenceEqual(order.Skip(2)));
      Check(db.ReadOrder(all).SequenceEqual(order.Where(id => id != 4)));
      Check(db.RestoreDeleted(removed) == 1 && db.ReadOrder(all).SequenceEqual(order));
      db.Backup(backup);
    }
    using (var reopened = new ClipStore(file))
    {
      Check(reopened.ReadOrder(all).SequenceEqual(order));
      Check(!reopened.TogglePin(2) && reopened.TogglePin(2));
      Check(reopened.ReadOrder(pins).First() == 2);
      Check(reopened.MovePinned(2, 3, true) && reopened.ReadOrder(pins).Last() == 2);
      reopened.SetSetting("pin_rank:3", "99999999999999999999");
      Check(reopened.ReadOrder(pins).First() == 3);
      var before = reopened.Find(pins).Select(x => x.Text).ToArray();
      var deleted = reopened.Delete(new long[] { 4 });
      reopened.RecordText("条目4", "b", Now + 45);
      Check(reopened.RestoreDeleted(deleted) == 0);
      Check(reopened.Find(pins).Select(x => x.Text).SequenceEqual(before));
    }
    using var imported = new ClipStore(Temp("custom-order-restore.db"));
    imported.Delete(new[] { imported.RecordText("旧", "", Now).Id });
    imported.Import(backup, Temp("custom-order-before.db"), Decode);
    Check(imported.Find(all).Select(x => x.Text).SequenceEqual(order.Select(id => "条目" + id)));
    Console.WriteLine("PASS custom pin order across filters, pages, recopy, undo, reopen and renumbered backup");
  }
}
