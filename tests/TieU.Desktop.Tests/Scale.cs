using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TieU.Desktop.History;
using TieU.Desktop.Services;
using TieU.Desktop.Themes;
using TieU.Storage;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  // Main 已检查窗口站。每个进程还需独立随机目录和只属于该样本的数据库标识。
  private static int RunScale(int count)
  {
    var startup = Stopwatch.StartNew();
    string nonce = Environment.GetEnvironmentVariable("TIEU_SCALE_ID") ?? "";
    var root = new DirectoryInfo(Environment.CurrentDirectory);
    Check(Guid.TryParseExact(nonce, "N", out _) && root.Name == "run-" + nonce &&
      root.Parent?.Name == "scale" && root.Parent.Parent?.Name == "reviews" &&
      File.ReadAllText(Path.Combine(root.FullName, "nonce")) == nonce, "isolated scale workspace");
    var files = new AppFiles(Folder, true);
    string marker = nonce + "-" + count;
    if (Environment.GetEnvironmentVariable("TIEU_SCALE_PHASE") == "schema")
    {
      Check(!File.Exists(files.Database), "fresh schema");
      using var empty = new ClipStore(files.Database);
      empty.SetSetting("scale_fixture", marker);
      empty.SetSetting("retention_days", "5");
      empty.SetSetting("theme", "light");
      Log.WriteLine("SCHEMA");
      return 0;
    }
    Check(Environment.GetEnvironmentVariable("TIEU_SCALE_PHASE") == "trial" &&
      File.Exists(files.Database) && new FileInfo(files.Database).Length is > 0 and < 268435456, "seeded scale database");
    using var ready = EventWaitHandle.OpenExisting(@"Local\TieU.Scale." + Path.GetFileName(Folder));
    var app = CreateApplication();
    app.DispatcherUnhandledException += (_, e) =>
    {
      Log.WriteLine("WPF " + e.Exception);
      e.Handled = true;
      app.Shutdown(1);
    };
    _ = app.Dispatcher.BeginInvoke(new Action(async () =>
    {
      try
      {
        await ExerciseScale(files, count, marker, ready, startup);
        Log.WriteLine("PASS scale " + count + " checks " + _checks);
        app.Shutdown(0);
      }
      catch (Exception error) { Log.WriteLine(error); app.Shutdown(1); }
    }));
    return app.Run();
  }

  private static void Metric(string key, double value) =>
    Log.WriteLine("scale " + key + " " + value.ToString("0.####", CultureInfo.InvariantCulture));

  private static async Task ExerciseScale(AppFiles files, int count, string marker, EventWaitHandle ready, Stopwatch startup)
  {
    var timer = Stopwatch.StartNew();
    using var data = new StoreQueue(files.Database);
    var options = await data.Ready;
    Metric("storeOpenMs", timer.Elapsed.TotalMilliseconds);
    Check(await data.Run(db => db.GetSetting("scale_fixture") == marker), "synthetic seed belongs to run");
    Palette.Apply(options.Theme);
    using var session = new HistorySession(files, data, options);
    // 只测面板，不注册热键或启动监听器。清理使用正式队列和会话实现。
    await session.CleanAsync();
    var panel = new MainWindow(session);
    try
    {
      using var process = Process.GetCurrentProcess();
      AppDomain.MonitoringIsEnabled = true;
      using var queue = new QueueProbe(data);
      var run = new ScalePanel(panel, session, process, queue, count);
      await run.FirstList(ready, startup);
      await run.Exercise();
      Check(!File.Exists(Path.Combine(Folder, "status.log")), "no diagnostics");
    }
    finally
    {
      panel.Release();
      panel.Close();
      await data.CloseAsync();
    }
  }

  // 独立采样线程能观察 Dispatcher 同步布局期间的积压。采样峰值仅是下界。
  private sealed class QueueProbe : IDisposable
  {
    private readonly ManualResetEvent _stop = new(false);
    private readonly Thread _thread;
    private readonly BlockingCollection<Action<ClipStore>> _jobs;
    private int _peak;

    internal QueueProbe(StoreQueue data)
    {
      _jobs = (BlockingCollection<Action<ClipStore>>)typeof(StoreQueue)
        .GetField("_jobs", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(data)!;
      _thread = new Thread(() =>
      {
        do
        {
          int depth = _jobs.Count;
          int seen = Volatile.Read(ref _peak);
          if (depth > seen) Interlocked.CompareExchange(ref _peak, depth, seen);
        } while (!_stop.WaitOne(2));
      }) { IsBackground = true };
      _thread.Start();
    }

    internal int Reset() => Math.Max(_jobs.Count, Interlocked.Exchange(ref _peak, 0));
    public void Dispose()
    {
      _stop.Set();
      _thread.Join();
      _stop.Dispose();
    }
  }

  private sealed class ScalePanel(MainWindow panel, HistorySession session, Process process, QueueProbe queue, int count)
  {
    private const BindingFlags Internal = BindingFlags.NonPublic | BindingFlags.Instance;
    // 直接调用 Ctrl+End 和 Ctrl+Home 对应的生产分支，无需系统修饰键。
    private static readonly MethodInfo Move = typeof(MainWindow).GetMethod("MoveTo", Internal)!;
    private static readonly FieldInfo Pages = typeof(PagedHistory).GetField("_pages", Internal)!;
    private static readonly FieldInfo Images = typeof(PagedHistory).GetField("_images", Internal)!;
    private static readonly FieldInfo Pending = typeof(PagedHistory).GetField("_pending", Internal)!;
    private readonly ConditionalWeakTable<ListBoxItem, ClipIndex> containers = new();
    private sealed class ClipIndex(int index) { public int Last = index; }
    private int containerCount, reuses;
    private int maxContainers, maxPages, maxRows, maxImages, maxVisuals, maxPending, maxAllocations;
    private ListBox List => panel.History;
    private ClipRow Selected => (ClipRow)List.SelectedItem;
    private ScrollViewer Viewer => Nodes<ScrollViewer>(List).First();

    // Framework 4.8 Dictionary 每次 Add、Remove 分别增加一次版本号。
    // 对正在使用的缓存，(版本号 + 当前页数) / 2 等于累计分配页数。启动时先校准。
    private static readonly FieldInfo Version = typeof(Dictionary<int, ClipRow[]>).GetField("version", Internal)
      ?? typeof(Dictionary<int, ClipRow[]>).GetField("_version", Internal)!;

    private static int Allocations(Dictionary<int, ClipRow[]> pages) =>
      ((int)Version.GetValue(pages)! + pages.Count) / 2;

    private static int Allocations(object? rows) =>
      rows is PagedHistory ? Allocations((Dictionary<int, ClipRow[]>)Pages.GetValue(rows)!) : 0;

    static ScalePanel()
    {
      var calibration = new Dictionary<int, ClipRow[]>();
      for (int i = 0; i < 10; i++)
      {
        calibration.Add(i, Array.Empty<ClipRow>());
        if (i >= 6) calibration.Remove(i - 6);
        Check(Allocations(calibration) == i + 1, "page allocation counter calibration");
      }
    }

    private static IEnumerable<T> Nodes<T>(DependencyObject parent) where T : DependencyObject
    {
      for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
      {
        var child = VisualTreeHelper.GetChild(parent, i);
        if (child is T hit) yield return hit;
        else foreach (var nested in Nodes<T>(child)) yield return nested;
      }
    }

    private static int Visuals(DependencyObject root)
    {
      int total = 1;
      for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        total += Visuals(VisualTreeHelper.GetChild(root, i));
      return total;
    }

    private ListBoxItem[] VisibleRows() => Nodes<ListBoxItem>(List).Where(item =>
    {
      if (!item.IsVisible || item.DataContext is not ClipRow) return false;
      double y = item.TranslatePoint(default, List).Y;
      return y < List.ActualHeight && y + item.ActualHeight > 0;
    }).ToArray();

    // 不迭代 Items 或调用数据索引器，避免因探测而物化全部记录或触发缩略图加载。
    private void PendingCount(PagedHistory rows)
    {
      maxPending = Math.Max(maxPending, ((LinkedList<int>)Pending.GetValue(rows)!).Count);
      Check(maxPending <= 6, "pending pages bounded");
    }

    private void Observe()
    {
      if (!List.IsVisible || List.ItemsSource is not PagedHistory rows) return;
      var pages = (Dictionary<int, ClipRow[]>)Pages.GetValue(rows)!;
      var images = (ICollection)Images.GetValue(rows)!;
      PendingCount(rows);
      var items = Nodes<ListBoxItem>(List).ToArray();
      foreach (var item in items)
      {
        if (item.DataContext is not ClipRow row) continue;
        if (!containers.TryGetValue(item, out var prior))
        {
          containers.Add(item, new ClipIndex(row.Index));
          containerCount++;
        }
        else if (prior.Last != row.Index)
        {
          prior.Last = row.Index;
          reuses++;
        }
      }
      maxContainers = Math.Max(maxContainers, items.Length);
      maxPages = Math.Max(maxPages, pages.Count);
      maxRows = Math.Max(maxRows, pages.Values.Sum(page => page.Length));
      maxImages = Math.Max(maxImages, images.Count);
      maxVisuals = Math.Max(maxVisuals, Visuals(List));
      Check(maxContainers <= 40 && maxPages <= 6 && maxRows <= 384 && maxImages <= 20, "virtualization bounds");
    }

    private void Memory(string phase)
    {
      process.Refresh();
      Metric(phase + "PrivateMiB", process.PrivateMemorySize64 / 1048576d);
      Metric(phase + "WorkingMiB", process.WorkingSet64 / 1048576d);
      Metric(phase + "ManagedMiB", GC.GetTotalMemory(false) / 1048576d);
    }

    private async Task Time(string key, Func<Task> action)
    {
      var prior = List.ItemsSource as PagedHistory;
      int allocated = Allocations(prior);
      int ready = 0;
      void OnReady() => ready++;
      if (prior != null) prior.PageReady += OnReady;
      queue.Reset();
      long initial = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
      var timer = Stopwatch.StartNew();
      try { await action(); }
      finally
      {
        timer.Stop();
        long bytes = AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize - initial;
        if (prior != null) prior.PageReady -= OnReady;
        int peak = queue.Reset();
        int pages = Allocations(List.ItemsSource) - (ReferenceEquals(prior, List.ItemsSource) ? allocated : 0);
        string prefix = key.Substring(0, key.Length - 2);
        Metric(key, timer.Elapsed.TotalMilliseconds);
        Metric(prefix + "PageAllocations", pages);
        if (prior != null && ReferenceEquals(prior, List.ItemsSource)) Metric(prefix + "PageReady", ready);
        maxAllocations = Math.Max(maxAllocations, pages);
        Metric(prefix + "QueuePeak", peak);
        Metric(prefix + "AllocatedKiB", bytes / 1024d);
      }
      Observe();
    }
    private static async Task Settle(Func<bool> done, string reason)
    {
      var timeout = Stopwatch.StartNew();
      while (true)
      {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        if (done()) return;
        if (timeout.ElapsedMilliseconds > 8000) throw new TimeoutException(reason);
        await Task.Delay(2);
      }
    }

    private async Task Frame(int total, int selected = -1, bool images = false)
    {
      bool Visible()
      {
        panel.UpdateLayout();
        if (List.ItemsSource is PagedHistory rows) PendingCount(rows);
        if (List.Items.Count != total || !panel.IsVisible) return false;
        if (total == 0) return panel.Empty.IsVisible && !panel.Commit.IsEnabled;
        var visible = VisibleRows();
        if (visible.Length == 0 || visible.Any(v => !((ClipRow)v.DataContext).Ready)) return false;
        if (selected >= 0 && (List.SelectedIndex != selected || !panel.Commit.IsEnabled ||
            !visible.Any(v => v.IsSelected && ((ClipRow)v.DataContext).Index == selected &&
              ReferenceEquals(v.DataContext, Selected)))) return false;
        if (images && visible.Any(v => !Nodes<Image>(v).Any(image => image.IsVisible &&
            image.Source is BitmapSource { PixelWidth: 200, PixelHeight: 160 }))) return false;
        return true;
      }
      try { await Settle(Visible, $"visible rows {total}, selected {selected}, images {images}"); }
      catch (TimeoutException)
      {
        var indices = VisibleRows().Select(v =>
        {
          var row = (ClipRow)v.DataContext;
          return $"{row.Index}/{row.Item?.Id}/{v.IsSelected}/{ReferenceEquals(row, List.SelectedItem)}";
        });
        var current = List.SelectedItem as ClipRow;
        Log.WriteLine($"count={List.Items.Count} selected={List.SelectedIndex}/{current?.Item?.Id} " +
          $"offset={Viewer.VerticalOffset} " +
          $"commit={panel.Commit.IsEnabled} rows={string.Join(",", indices)}");
        throw;
      }
    }

    // Word 在查询完成时更新。事件只作完成信号，按可见容器就绪计时。
    private async Task Reload(Action trigger, int total, int index = 0, bool images = false)
    {
      var changed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      void Notify(object? sender, PropertyChangedEventArgs args)
      {
        if (args.PropertyName == nameof(MainWindow.Word)) changed.TrySetResult(true);
      }
      panel.PropertyChanged += Notify;
      try
      {
        trigger();
        if (await Task.WhenAny(changed.Task, Task.Delay(15000)) != changed.Task) throw new TimeoutException("reload");
      }
      finally { panel.PropertyChanged -= Notify; }
      await Frame(total, index, images);
    }

    internal Task Open(string key, int total) => Time(key, async () =>
    {
      await panel.OpenAsync(false);
      await Frame(total, 0);
      Check(Selected.Item?.Id == count - 48 && Selected.Pinned, "newest pinned first");
    });

    internal async Task FirstList(EventWaitHandle ready, Stopwatch startup)
    {
      double shown = -1, logical = -1, keyboard = -1;
      void Show(object sender, DependencyPropertyChangedEventArgs e)
      {
        if (panel.IsVisible) shown = startup.Elapsed.TotalMilliseconds;
      }
      void Focus(object sender, RoutedEventArgs e) => logical = startup.Elapsed.TotalMilliseconds;
      void Active(object sender, KeyboardFocusChangedEventArgs e) => keyboard = startup.Elapsed.TotalMilliseconds;
      panel.IsVisibleChanged += Show;
      panel.Search.GotFocus += Focus;
      panel.Search.GotKeyboardFocus += Active;
      try
      {
        await Open("firstPanelMs", count);
        double started = startup.Elapsed.TotalMilliseconds;
        ready.Set();
        Metric("appToListMs", started);
        Metric("appToShownMs", shown);
        Metric("appToLogicalFocusMs", logical);
        Metric("appToKeyboardFocusMs", keyboard);
        Metric("listHeightDip", List.ActualHeight);
        Metric("initialContainers", maxContainers);
        Memory("ready");
        await Time("firstPageDownMs", async () =>
        {
          KeyPress(panel, Key.PageDown);
          await Frame(count, PageStep);
        });
        Metric("appToFirstKeyCompleteMs", startup.Elapsed.TotalMilliseconds);
      }
      finally
      {
        panel.IsVisibleChanged -= Show;
        panel.Search.GotFocus -= Focus;
        panel.Search.GotKeyboardFocus -= Active;
      }
    }

    private int PageStep => Math.Max(1, (int)(List.ActualHeight / 62));

    private long Expected(int index)
    {
      if (index < count / 50) return count - 48 - 50 * index;
      int position = index - count / 50;
      return count - 50 * (position / 49) - position % 49 - (position % 49 == 48 ? 1 : 0);
    }

    private void CheckVisibleOrder()
    {
      var rows = VisibleRows().Select(v => (ClipRow)v.DataContext).OrderBy(row => row.Index).ToArray();
      Check(rows.Length > 0 && rows.All(row => row.Item?.Id == Expected(row.Index)) &&
        rows.Last().Index - rows.First().Index == rows.Length - 1, "ordered visible IDs");
    }

    private async Task Jump(int index)
    {
      Move.Invoke(panel, new object[] { index, true });
      await Frame(count, index);
      Check(Selected.Item?.Id == Expected(index), "jump reached exact ID");
    }

    // 模拟拖动滚动条。每次要求 WPF 布局，最后才让数据库队列追上视口。
    private async Task RapidScroll()
    {
      var offsets = new HashSet<double>();
      var viewer = Viewer;
      foreach (double part in new[] { .14, .4, .92, .2, .7, .58, .78, .48, .85, .33, .67, .25 })
      {
        viewer.ScrollToVerticalOffset(Math.Floor(viewer.ScrollableHeight * part));
        panel.UpdateLayout();
        offsets.Add(viewer.VerticalOffset);
        PendingCount((PagedHistory)List.ItemsSource);
      }
      Check(offsets.Count >= 10, "rapid scroll covered distinct offsets");
      await Frame(count);
      CheckVisibleOrder();
    }

    private async Task Navigate()
    {
      int initial = containerCount;
      int reused = reuses;
      int peakIndex = 0;
      for (int i = 0; i < 24; i++)
      {
        bool down = i < 20;
        int step = PageStep;
        int index = Math.Max(0, Math.Min(count - 1, List.SelectedIndex + (down ? step : -step)));
        await Time("pageKeyMs", async () =>
        {
          KeyPress(panel, down ? Key.PageDown : Key.PageUp);
          await Frame(count, index);
        });
        peakIndex = Math.Max(peakIndex, List.SelectedIndex);
        CheckVisibleOrder();
      }
      Check(peakIndex >= 64, "keyboard advanced across a page boundary");

      for (int cycle = 0; cycle < 4; cycle++)
      {
        foreach (double fraction in new[] { .18, .79, .42 })
        {
          await Time("scrollMs", async () =>
          {
            double start = Viewer.VerticalOffset;
            Viewer.ScrollToVerticalOffset(Viewer.ScrollableHeight * fraction);
            await Frame(count);
            Check(Math.Abs(start - Viewer.VerticalOffset) > 1, "scroll moved");
          });
          CheckVisibleOrder();
        }
        await Time("scrollEndMs", async () =>
        {
          Viewer.ScrollToBottom();
          await Frame(count);
          Check(VisibleRows().Any(v => ((ClipRow)v.DataContext).Item?.Id == 1),
            $"oldest in viewport at {Viewer.VerticalOffset}/{Viewer.ScrollableHeight}");
        });
        CheckVisibleOrder();
        await Time("jumpFirstMs", () => Jump(0));
        await Time("jumpLastMs", () => Jump(count - 1));
        await Jump(count - 1 - PageStep);
        await Time("pageToOldestMs", async () =>
        {
          KeyPress(panel, Key.PageDown);
          await Frame(count, count - 1);
          Check(Selected.Item?.Id == 1, "page key reached oldest ID");
        });
        await Time("oldestPreviewMs", async () =>
        {
          KeyPress(panel, Key.F2);
          await Settle(() => panel.Preview.IsVisible && panel.Preview.Editor.Text.Contains("#000001"), "oldest preview");
        });
        await Click(panel.Back);
        await Jump(0);

        await Time("rapidScrollMs", RapidScroll);
        await Time("returnToSelectionMs", async () =>
        {
          if (cycle % 2 == 0)
          {
            Viewer.ScrollToTop();
            await Frame(count, 0);
          }
          else await Jump(0);
          Check(Selected.Item?.Id == count - 48, "same pinned item after rapid scrolling");
        });
      }
      if (count >= 1000)
      {
        // 必须选未缓存页，较小样本可能恰好把中间行留在最近读过的六页中。
        var pages = (Dictionary<int, ClipRow[]>)Pages.GetValue(List.ItemsSource)!;
        int waiting = Enumerable.Range(0, 7).Select(i => count / 2 + 64 * i)
          .First(index => !pages.ContainsKey(index / 64));
        Move.Invoke(panel, new object[] { waiting, true });
        Check(List.SelectedIndex == waiting && !Selected.Ready, "selected page is still loading");
        await RapidScroll();
        await Time("returnLoadingMs", () => Jump(waiting));
        await Jump(0);
      }
      Metric("navigationNewContainers", containerCount - initial);
      Metric("navigationRebindings", reuses - reused);
      Check(reuses > reused, "visual containers rebound during scrolling");
    }

    private async Task Search()
    {
      var terms = new[] {
        ("Common", "剪贴板", count - count / 100), ("Rare", "probe", count / 100),
        ("Two", "项目", count - count / 100), ("Deep", "深处标记", count / 20),
        ("Miss", "无匹配项", 0), ("Oldest", "#000001", 1), ("Clear", "", count)
      };
      for (int cycle = 0; cycle < 4; cycle++)
      foreach (var (key, term, hits) in terms)
      {
        await Time("search" + key + "Ms", () => Reload(() => panel.Search.Text = term, hits));
        Check(panel.Word == term && (hits == 0 || Selected.Title.IndexOf(term, StringComparison.OrdinalIgnoreCase) >= 0),
          "correct search result " + key);
        if (key == "Oldest") Check(Selected.Item?.Id == 1, "oldest exact hit");
        if (key == "Deep" && cycle == 0)
        {
          KeyPress(panel, Key.F2);
          await Settle(() => panel.Preview.IsVisible && panel.Preview.Editor.Text.Length > 1300 &&
            panel.Preview.Editor.Text.Contains(term), "full long text");
          await Click(panel.Back);
        }
      }
    }

    private async Task Photos()
    {
      var tab = panel.Tabs.Children.OfType<RadioButton>().Single(b => (string)b.Tag == "Image");
      int total = count / 100;
      for (int cycle = 0; cycle < 4; cycle++)
      {
        await Time("imageTabMs", () => Reload(() => tab.IsChecked = true, total, 0, true));
        Check(Selected.Item?.Id == count - 90 && Selected.IsImage, "newest image");
        await Time("imagePreviewMs", async () =>
        {
          KeyPress(panel, Key.F2);
          await Settle(() => panel.Preview.Picture.Source is BitmapSource { PixelWidth: 800, PixelHeight: 640 },
            "full PNG preview");
        });
        await Click(panel.Back);
        if (total > 1)
        {
          foreach (double part in new[] { .3, .65, 1d, .15, .8, 0d })
          {
            await Time("imageScrollMs", async () =>
            {
              Viewer.ScrollToVerticalOffset(Viewer.ScrollableHeight * part);
              await Frame(total, -1, true);
            });
            var rows = VisibleRows().Select(v => (ClipRow)v.DataContext).ToArray();
            Check(rows.All(r => r.Item?.Id == count - 90 - 100 * r.Index), "image order");
            if (part == 1) Check(rows.Any(r => r.Item?.Id == 10), "oldest photo");
          }
        }
        await Reload(() => panel.All.IsChecked = true, count);
      }
    }

    private async Task Mutate()
    {
      for (int cycle = 0; cycle < 4; cycle++)
      {
        int index = count / 50;
        await Jump(index);
        Check(Selected.Item?.Id == count && Selected.Item.ByteCount > 4000, "long synthetic text for delete");
        await Time("deleteMs", () => Reload(() => KeyPress(panel, Key.Delete), count - 1, index));
        Check(panel.UndoButton.IsVisible && Selected.Item?.Id != count, "delete with undo available");
        await Time("undoMs", () => Reload(() =>
          panel.UndoButton.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent)), count));
        Check(await session.Data.Run(db => db.Get(count)?.Text?.Contains("深处标记") == true), "undo restored full content");
      }
      panel.Conceal();
      int expired = count / 4 - (count / 4 + 48) / 50;
      session.Preferences.Days = 3;
      await Time("expireMs", session.CleanAsync);
      Check(await session.Data.Run(db => db.Count(new ClipQuery()) == count - expired &&
        db.Count(new ClipQuery { Filter = ClipFilter.Pinned }) == count / 50), "expired only unpinned");
      Metric("expiredRows", expired);
      await Open("afterExpiryMs", count - expired);
      await Time("clearUnpinnedMs", async () =>
      {
        int removed = await session.Data.Run(db => db.ClearUnpinned(db.PlanClearUnpinned()));
        Check(removed == count - expired - count / 50, "clear count");
        await panel.ResetAfterClearAsync();
        await Frame(count / 50, 0);
      });
    }

    private Task<ImagePayload[]> SaveImageBatch() => session.Data.Run(db => Enumerable.Range(0, 10).Select(i =>
    {
      int id = i * 100 + 10;
      var clip = db.Get(id)!;
      return new ImagePayload(clip.Png!, db.GetThumbnail(id)!, clip.Width, clip.Height);
    }).ToArray());

    private async Task ExpireImageBatch(ImagePayload[] images)
    {
      // 原先散布在四天里的十张独立 PNG 现在同时过期。4 MiB 分批预算先于 128 行用尽。
      long time = DateTimeOffset.UtcNow.AddDays(-4).ToUnixTimeMilliseconds();
      await session.Data.Execute(db =>
      {
        foreach (var image in images) db.RecordImage(image, "", time);
      });
      Check(await session.Data.Run(db => db.CountExpired(time + 1) == 10), "ten pending photos");
      await Time("expireImageBatchMs", session.CleanAsync);
      Check(await session.Data.Run(db => db.Count(new ClipQuery()) == count / 50), "all photo batches expired");
    }

    internal async Task Exercise()
    {
      Check(VirtualizingPanel.GetIsVirtualizing(List) &&
        VirtualizingPanel.GetVirtualizationMode(List) == VirtualizationMode.Recycling &&
        VirtualizingPanel.GetScrollUnit(List) == ScrollUnit.Item && Viewer.CanContentScroll &&
        Nodes<VirtualizingStackPanel>(List).Any(), "real virtualized panel");
      for (int i = 0; i < 4; i++)
      {
        panel.Conceal();
        Check(List.ItemsSource == null && List.Items.Count == 0, "hidden rows released");
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Open("reopenMs", count);
      }
      await Navigate();
      Memory("navigation");
      await Search();
      Memory("search");
      await Photos();
      Memory("images");
      var batch = count >= 1000 ? await SaveImageBatch() : null;
      await Mutate();
      panel.Conceal();
      if (batch != null) await ExpireImageBatch(batch);
      await Task.Delay(200);
      Check(!panel.IsVisible && List.ItemsSource == null && panel.Preview.Picture.Source == null &&
        panel.Preview.Editor.Text.Length == 0, "released after stress");
      Memory("hidden");
      Metric("maxContainers", maxContainers);
      Metric("maxVisuals", maxVisuals);
      Metric("maxPages", maxPages);
      Metric("maxRows", maxRows);
      Metric("maxImages", maxImages);
      Metric("maxPending", maxPending);
      Metric("maxActionPageAllocations", maxAllocations);
      Check(maxAllocations <= 48, "unexpected whole-list allocation");
      Metric("peakWorkingMiB", process.PeakWorkingSet64 / 1048576d);
    }
  }
}
