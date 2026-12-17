using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Services;
using TieU.Storage;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  private static async Task Regression(MainWindow panel, HistorySession session)
  {
    var data = session.Data;
    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var added = new List<long>();
    await Until(() => panel.History.IsVisible && panel.Commit.IsEnabled, "reopened panel accepts keyboard input");
    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    long[] VisibleIds() => panel.History.Items.Cast<ClipRow>().Select(row => row.Item!.Id).ToArray();
    var original = VisibleIds();
    Check(original.Length == 7 && panel.History.SelectedIndex == 0, "regression starting state");
    await CheckImageZoom(panel);
    var calendar = (PagedHistory)panel.History.ItemsSource;
    var firstToday = calendar.Cast<ClipRow>().FirstOrDefault(row => row.Group == "今天");
    DateTime tomorrow = DateTime.Today.AddDays(1).AddHours(12);
    calendar.RefreshTimes(tomorrow);
    Check(firstToday == null || firstToday.Group == "昨天", "midnight snapshot day rollover");
    Check(!calendar[1].Detail.Contains("刚刚") && panel.History.SelectedIndex == 0 &&
      VisibleIds().SequenceEqual(original), "clock tick preserves IDs and selection");
    calendar.RefreshTimes(DateTime.Now);
    Check(firstToday == null || firstToday.Group == "今天", "local date restored");
    try
    {
      // Deliver the same post-commit notification as the listener, without touching a clipboard.
      var changed = typeof(HistorySession).GetField(nameof(HistorySession.Changed),
        BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(session) as Action;
      Check(changed != null && !panel.History.IsMouseOver, "arrival without pointer interaction");
      added.Add(await data.Run(db => db.RecordText("刷新前一条", "Arrival", now - 2).Id));
      await Until(() => Keyboard.Modifiers == ModifierKeys.None, "plain keyboard navigation");
      changed!();
      KeyPress(panel, Key.Down);
      await ArrivalSettled();
      Check(panel.Refresh.IsVisible && VisibleIds().SequenceEqual(original) &&
        ((ClipRow)panel.History.SelectedItem).Item?.Id == original[1], "down before queued refresh keeps selection");
      added.Add(await data.Run(db => db.RecordText("刷新后一条", "Arrival", now - 1).Id));
      changed();
      await ArrivalSettled();
      Check(panel.Refresh.IsVisible && ((ClipRow)panel.History.SelectedItem).Item?.Id == original[1],
        "new capture after down keeps selection");
      await Click(panel.Refresh);
      await Until(() => panel.History.Items.Count == 9 && !panel.Refresh.IsVisible, "explicit refresh");

      await CheckPageOrder(data, added, now);
      // Six 64-row pages were enough to hide WPF's full-list measurement until row 385.
      await data.Execute(db =>
      {
        for (int i = 0; i < 224; i++)
        {
          string body = i % 2 == 0 ? new string('验', 120) : "短";
          added.Add(db.RecordText(body + i, "Measure", now - 3000 - i).Id);
        }
      });
      for (int i = 0; i < 3; i++)
      {
        await panel.ReloadAsync();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var source = (PagedHistory)panel.History.ItemsSource;
        Check(source.Count > 384 && source[0].Ready && source[1].Ready &&
          ReferenceEquals(panel.History.SelectedItem, source[0]), "initial page retained past six-page limit");
        KeyPress(panel, Key.Down);
        Check(panel.History.SelectedIndex == 1 && panel.PreviewButton.IsEnabled &&
          ReferenceEquals(panel.History.SelectedItem, source[1]), "first move actionable with a large list");
      }
      await Click(panel.PreviewButton);
      await Until(() => panel.Preview.IsVisible, "large list preview");
      changed();
      await Click(panel.Back);
      await ArrivalSettled();
      Check(panel.History.SelectedIndex == 1 && panel.Refresh.IsVisible, "return from preview keeps position");
      const string term = "尾部%_命中";
      string prefix = new string('前', 550);
      await data.Execute(db =>
      {
        added.Add(db.RecordText(prefix + term + "甲", "LongText", now).Id);
        added.Add(db.RecordText(prefix + term + "乙", "LongText", now).Id);
        added.Add(db.RecordText(prefix + "尾部任意命中", "LongText", now).Id);
      });
      panel.Search.Text = term;
      await Until(() => panel.Word == term, "deep search complete");
      var matches = panel.History.Items.Cast<ClipRow>().ToArray();
      Check(matches.Length == 2 && matches.All(r => r.Title.Contains(term)) &&
        matches[0].Title != matches[1].Title, "show literal match and context beyond the first 320 characters");

      // Break the thumbnail's IHDR CRC only. The full PNG must still open from this row.
      var image = ImageCodec.FromPng(File.ReadAllBytes(@"assets\tieu-2\icon-32.png"));
      var bad = (byte[])image.Thumbnail.Clone();
      bad[29] ^= 1;
      var payload = new ImagePayload(image.Png, bad, image.Width, image.Height);
      var id = await data.Run(db => db.RecordImage(payload, "BadThumb", now).Id);
      added.Add(id);
      panel.Search.Clear();
      await panel.ReloadAsync();
      var photo = (ClipRow)panel.History.Items[1];
      Check(photo.Item?.Id == id && photo.IsImage, "damaged thumbnail row in viewport");
      await Until(() => photo.MissingThumbnail || panel.Empty.IsVisible, "thumbnail decode complete");
      Check(photo.MissingThumbnail && !panel.Empty.IsVisible &&
        panel.History.Items.Count == original.Length + added.Count, "thumbnail failure stays local");
      panel.History.SelectedIndex = photo.Index;
      await Click(panel.PreviewButton);
      await Until(() => panel.Preview.Picture.Source != null, "original PNG still available");
      await Click(panel.Back);
    }
    finally
    {
      await data.Execute(db => db.Delete(added));
      panel.Search.Clear();
      await panel.ReloadAsync();
    }
    Check(panel.History.SelectedIndex == 0 && VisibleIds().SequenceEqual(original), "regression restored fixtures");
    Log.WriteLine("PASS keyboard selection, ordered paging, late literal match, isolated thumbnail failure");

    async Task ArrivalSettled()
    {
      // Allow the 85 ms timer to run, then drain the store and WPF continuations.
      await Task.Delay(170);
      await data.Execute(_ => { });
      await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    }
  }

  private static async Task CheckImageZoom(MainWindow panel)
  {
    var preview = panel.Preview;
    panel.History.SelectedIndex = 3;
    await Click(panel.PreviewButton);
    await Until(() => preview.Picture.Source != null, "image-ready zoom");
    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    Check(preview.IsImage && preview.Scroller.IsKeyboardFocusWithin, "keyboard focus for bitmap");
    for (int i = 0; i < 5; i++) await Click(preview.Larger);
    var scroll = preview.Scroller;
    await Until(() => scroll.ScrollableHeight > 0 && scroll.ScrollableWidth > 0, "both scroll axes");
    Check(Math.Abs(scroll.ScrollableWidth / 2 - scroll.HorizontalOffset) < 3 &&
      Math.Abs(scroll.ScrollableHeight / 2 - scroll.VerticalOffset) < 3, "button zoom holds image center");
    scroll.ScrollToHorizontalOffset(66);
    scroll.ScrollToVerticalOffset(87);
    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    double ratioX = (scroll.HorizontalOffset + scroll.ViewportWidth * .5) / preview.Picture.Width;
    double ratioY = (scroll.VerticalOffset + scroll.ViewportHeight * .5) / preview.Picture.Height;
    Check(preview.HandleZoom(Key.OemPlus), "keyboard zoom");
    await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    Check(Math.Abs((scroll.HorizontalOffset + scroll.ViewportWidth * .5) / preview.Picture.Width - ratioX) < .005 &&
      Math.Abs((scroll.VerticalOffset + scroll.ViewportHeight * .5) / preview.Picture.Height - ratioY) < .005,
      "zoom holds panned center");
    await Snap(panel, "zoom");
    for (int i = 0; i < 20; i++) preview.HandleZoom(Key.Add);
    Check(!preview.Larger.IsEnabled && preview.Percent.Content as string == "800%", "zoom bound");
    Check(preview.HandleZoom(Key.D1) && preview.Percent.Content as string == "100%", "native-size shortcut");
    await Click(preview.FitButton);
    Check(preview.HandleZoom(Key.D0) && !preview.HandleZoom(Key.Z), "fit shortcut");
    await Until(() => scroll.ScrollableWidth == 0 && scroll.ScrollableHeight == 0, "fit restored");
    await Click(panel.Back);
    panel.History.SelectedIndex = 0;
  }

  private static async Task CheckPageOrder(StoreQueue data, List<long> added, long now)
  {
    const string term = "跳页验收";
    var ids = new long[192];
    await data.Execute(db =>
    {
      for (int i = 0; i < ids.Length; i++)
      {
        ids[i] = db.RecordText(term + i, "Page", now - 1000 - i).Id;
        added.Add(ids[i]);
      }
    });
    // Bind no ListBox here so WPF cannot prefetch the pages before the simulated changes.
    Exception? failure = null;
    Task<PagedHistory> OpenPage() => PagedHistory.OpenAsync(data, new ClipQuery { Text = term },
      new List<long>(), error => failure = error, CancellationToken.None);
    using var rows = await OpenPage();
    Check(rows.Count == ids.Length && rows[0].Item?.Id == ids[0], "paged search first page");
    var newest = await data.Run(db => db.RecordText(term + "新增", "Page", now).Id);
    added.Add(newest);
    // Load the last page before the middle one. A live OFFSET mixed with a stale cursor
    // can otherwise duplicate the boundary row and hide the oldest entry.
    await Until(() => rows[191].Ready, "jump to last page");
    await Until(() => rows[127].Ready, "jump back to middle page");
    Check(rows.Cast<ClipRow>().Select(r => r.Item?.Id ?? 0).SequenceEqual(ids), "all snapshot IDs exactly once");
    using var refreshed = await OpenPage();
    Check(refreshed.Count == ids.Length + 1 && refreshed[0].Item?.Id == newest, "refreshed order includes insertion");
    await data.Execute(db => db.Delete(new[] { newest }));
    added.Remove(newest);
    await Until(() => refreshed[192].Ready, "tail after removing another record");
    Check(refreshed[192].Item?.Id == ids[191], "removing a newer entry keeps the oldest reachable");
    await data.Execute(db => db.Delete(new[] { ids[190] }));
    added.Remove(ids[190]);
    await Until(() => refreshed[190].Ready, "page with an expired record");
    Check(refreshed[190].Item?.Id == ids[189] && !refreshed[191].Ready && refreshed[191].Detail.Length > 0 &&
      refreshed[192].Item?.Id == ids[191] && failure == null, "expired row marked, neighbors preserved");
  }
}
