using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TieU.Storage;

namespace TieU.Storage.Tests;

internal static partial class Program
{
  private static void PanelSnapshots()
  {
    string file = Temp("panel-order.db");
    using var store = new ClipStore(file);
    var query = new ClipQuery();
    Reject<ArgumentOutOfRangeException>(() => store.ReadPanel(query, 0));
    Reject<ArgumentOutOfRangeException>(() => store.ReadPanel(query, 1000));
    Check(store.ReadPanel(query, 64).order.Count == 0);
    using (var connection = Database.Open(file))
    using (var transaction = connection.BeginTransaction())
    using (var writer = new ClipWriter(connection))
    {
      for (int i = 0; i < 8200; i++)
      {
        var item = ClipData.Text($"模拟-{i}", "Writer", Now + i);
        Check(writer.Save(item, ClipData.Digest(item), merge: false));
      }
      transaction.Commit();
    }

    var first = store.ReadPanel(query, 64);
    var repeat = store.ReadPanel(query, 64);
    Check(first.order.Count == 8200 && first.first.Count == 65 && ReferenceEquals(first.order, repeat.order));
    Check(first.first.Select(item => item.Id).SequenceEqual(first.order.Take(65)));
    Reject<NotSupportedException>(() => ((IList<long>)repeat.order)[0] = -1);
    var filter = store.ReadPanel(new ClipQuery { Text = "模拟-8" }, 64);
    Check(filter.order.Count < first.order.Count && filter.order.Count > 64 &&
      ReferenceEquals(store.ReadPanel(query, 64).order, first.order));
    var pinned = first.order.Last();
    store.TogglePin(pinned);
    var removed = store.ReadPanel(query, 64);
    Check(removed.order.Count == 8200 && removed.order[0] == pinned && removed.first[0].Id == pinned);
    var hidden = new ClipQuery { HidePinned = true };
    var collapsed = store.ReadPanel(hidden, 64);
    Check(collapsed.order.SequenceEqual(removed.order.Skip(1)) && store.CountPinned() == 1);
    Check(ReferenceEquals(collapsed.order, store.ReadPanel(hidden, 64).order));
    Check(store.ReadPanel(query, 64).order.SequenceEqual(removed.order));
    using var external = new ClipStore(file);
    external.TogglePin(pinned);
    var ordinary = store.ReadPanel(query, 64);
    Check(ordinary.order.SequenceEqual(first.order) && ordinary.first[0].Id != pinned && removed.order[0] == pinned);
    var latest = external.RecordText("模拟-1", "Writer", Now + 40000);
    var refreshed = store.ReadPanel(query, 64);
    Check(refreshed.order[0] == latest.Id && refreshed.first[0].Id == latest.Id &&
      refreshed.order.Count == first.order.Count && first.order[0] != latest.Id);

    // Only one thread touches each connection. A writer may commit between the
    // page and order SELECTs. A reader still needs one internally consistent view.
    using var started = new ManualResetEventSlim();
    var concurrent = Task.Run(() =>
    {
      using var other = new ClipStore(file);
      started.Set();
      for (int i = 0; i < 80; i++)
        other.RecordText("同步-" + i, "Writer", Now + 50000 + i);
    });
    Check(started.Wait(5000));
    for (int i = 0; i < 40; i++)
    {
      var panel = store.ReadPanel(query, 64);
      Check(panel.first.Select(row => row.Id).SequenceEqual(panel.order.Take(panel.first.Count)));
    }
    concurrent.GetAwaiter().GetResult();
    var fresh = store.ReadPanel(query, 64);
    Check(fresh.order.Count == 8280 && fresh.first[0].Text == "同步-79");
    Check(fresh.order.SequenceEqual(store.ReadOrder(query)));
    Console.WriteLine("PASS order cache invalidation on recopy, same-count changes, queries and concurrent commits");
  }
}
