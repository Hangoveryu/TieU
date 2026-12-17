using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using TieU.Storage;

namespace TieU.Storage.Bench;

internal static class Program
{
  const long Now = 1797465600000L;
  const long Day = 86400000L;
  static readonly Dictionary<string, List<double>> Times = new();
  static readonly Dictionary<string, long> Memory = new();
  static int size;
  static string root = "";
  static string PathOf(string name) => Path.Combine(root, name);

  static int Main(string[] args)
  {
    try
    {
      Check(args.Length == 4 && Regex.IsMatch(args[1], @"^sample-[A-Za-z0-9_-]{6}$"));
      root = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, args[1]);
      size = int.Parse(args[2]);
      Check(size is 100 or 1000 or 10000 or 100000);
      Check((new DirectoryInfo(root).Attributes & FileAttributes.ReparsePoint) == 0);
      Check(Guid.TryParse(args[3], out _) && File.ReadAllText(PathOf("nonce")) == args[3]);
      if (args[0] == "seed") Prepare();
      else if (args[0] == "trial") Measure();
      else return 1;
      Console.WriteLine(new JavaScriptSerializer().Serialize(new { ms = Times, bytes = Memory }));
      return 0;
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine(ex.GetType().Name + " " + ex.StackTrace);
      return 1;
    }
  }

  static void Check(bool result)
  {
    if (!result) throw new InvalidDataException("Unexpected synthetic result");
  }

  static T Time<T>(string key, Func<T> action)
  {
    var timer = Stopwatch.StartNew();
    T value = action();
    timer.Stop();
    Add(key, timer.Elapsed.TotalMilliseconds);
    return value;
  }

  static void Add(string key, double value)
  {
    if (!Times.TryGetValue(key, out var values)) Times.Add(key, values = new());
    values.Add(value);
  }

  static ImagePayload Decode(byte[] png)
  {
    using var input = new MemoryStream(png);
    using var image = Image.FromStream(input, false, true);
    using var thumb = new Bitmap(image, 200, 160);
    using var output = new MemoryStream();
    thumb.Save(output, ImageFormat.Png);
    return new ImagePayload(png, output.ToArray(), image.Width, image.Height);
  }

  static void Prepare()
  {
    using var store = new ClipStore(PathOf("seed.db"));
    var legacy = Time("importLegacy", () => store.Import(PathOf("clipboard.db"), PathOf("before.db"), Decode));
    Check(legacy.IsLegacy && legacy.Added == size && legacy.Merged == 0 && legacy.Images == size / 100);
    Check(store.GetSetting("retention_days") == "5");
    Check(store.Get(1)!.Text!.Contains("#000001"));
    Check(store.Get(10)!.Png!.SequenceEqual(File.ReadAllBytes(PathOf("original.png"))));
    Check(store.GetThumbnail(10)!.Length > 0);
    Check(store.Count(new ClipQuery { Filter = ClipFilter.Pinned }) == size / 50);
    var ids = new HashSet<long>();
    ClipItem? cursor = null;
    var query = new ClipQuery();
    var watch = Stopwatch.StartNew();
    do
    {
      var page = store.Find(query, 200, cursor);
      if (page.Count == 0) break;
      foreach (var item in page) Check(ids.Add(item.Id) && item.Png == null);
      cursor = page[page.Count - 1];
    } while (true);
    Add("walk200", watch.Elapsed.TotalMilliseconds);
    Check(ids.Count == size && cursor!.Id == 1);
    Time("backup", () => { store.Backup(PathOf("export.db")); return true; });
    using var other = new ClipStore(PathOf("imported.db"));
    var merged = Time("importBackup", () => other.Import(PathOf("export.db"), PathOf("before2.db"), Decode));
    Check(!merged.IsLegacy && merged.Added == size && other.Count(query) == size);
    var plan = Time("planClear", other.PlanClearUnpinned);
    Check(plan.Count == size - size / 50);
    Check(Time("clearUnpinned", () => other.ClearUnpinned(plan)) == plan.Count);
    Check(other.Count(query) == size / 50 && other.Get(1) == null && other.Get(2)!.Pinned);
  }

  static void Snapshot(string name)
  {
    using var p = Process.GetCurrentProcess();
    Memory[name + "WorkingSet"] = p.WorkingSet64;
    Memory[name + "Private"] = p.PrivateMemorySize64;
    if (name == "after") Memory["peakWorkingSet"] = p.PeakWorkingSet64;
  }

  static void Measure()
  {
    string file = PathOf("trial.db");
    var all = new ClipQuery();
    Snapshot("before");
    var clock = Stopwatch.StartNew();
    var store = new ClipStore(file);
    double opening = clock.Elapsed.TotalMilliseconds;
    int initial = store.Expire(Now - 5 * Day);
    double cleaned = clock.Elapsed.TotalMilliseconds;
    var first = store.Find(all, 200);
    double loaded = clock.Elapsed.TotalMilliseconds;
    Add("open", opening);
    Add("startCleanup", cleaned - opening);
    Add("first200", loaded - cleaned);
    Add("ready200", loaded);
    Snapshot("ready");
    Check(initial == 0 && first.Count == Math.Min(size, 200) && first[0].Id == size - 48 && first[0].Pinned);
    var lastCursor = size > 200 ? store.FindAt(all, size - 201, 1)[0] : null;
    var common = new ClipQuery { Text = "剪贴板" };
    var rare = new ClipQuery { Text = "probe" };
    var miss = new ClipQuery { Text = "无匹配项" };
    var two = new ClipQuery { Text = "项目" };
    var images = new ClipQuery { Filter = ClipFilter.Image };
    int page = Math.Min(200, size);
    int hits = size - size / 100;
    var reads = new (string key, Func<int> run, int expected)[]
    {
      ("firstPage50", () => store.Find(all, 50).Count, 50),
      ("firstPage200", () => store.Find(all, 200).Count, page),
      ("lastPage200", () => store.FindAt(all, Math.Max(0, size - 200), 200).Count, page),
      ("cursorLast200", () => store.Find(all, 200, lastCursor).Count, page),
      ("searchCommon", () => store.Find(common, 200).Count, Math.Min(hits, 200)),
      ("searchRare", () => store.Find(rare, 200).Count, Math.Min(size / 100, 200)),
      ("searchMiss", () => store.Find(miss, 200).Count, 0),
      ("searchTwo", () => store.Find(two, 200).Count, Math.Min(hits, 200)),
      ("countAll", () => store.Count(all), size),
      ("countCommon", () => store.Count(common), hits),
      ("imagePage", () => store.Find(images, 200).Count, Math.Min(size / 100, 200)),
      ("getSources", () => store.GetSources().Count, 0),
      ("getThumbnail", () => store.GetThumbnail(10)!.Length > 0 ? 1 : 0, 1),
      ("getPng", () => store.Get(10)!.Png!.Length > 0 ? 1 : 0, 1)
    };
    foreach (var read in reads) Check(read.run() == read.expected);
    for (int round = 0; round < 4; round++)
      foreach (var read in reads) Check(Time(read.key, read.run) == read.expected);
    Check(store.Find(new ClipQuery { Text = "#000001" }).Single().Id == 1);
    Check(Time("copyLookup", () => store.Get(1))!.Id == 1);
    string repeated = store.Get(size - 48)!.Text!;
    var refreshed = Time("refreshText", () => store.RecordText(repeated, "", Now + 1));
    Check(refreshed.Id == size - 48 && refreshed.Pinned && refreshed.CreatedAt == Now + 1);
    string text = File.ReadAllText(PathOf("next.txt"));
    var added = Time("addText", () => store.RecordText(text, "", Now + 2));
    Check(added.Id == size + 1 && Time("togglePin", () => store.TogglePin(added.Id)));
    Check(Time("deleteText", () => store.Delete(new[] { added.Id })).Count == 1);
    var image = new ImagePayload(File.ReadAllBytes(PathOf("next.png")), File.ReadAllBytes(PathOf("next-thumb.png")), 800, 640);
    var img = Time("addImage", () => store.RecordImage(image, "", Now + 3));
    Check(img.Id == size + 2);
    var dup = Time("refreshImage", () => store.RecordImage(image, "", Now + 4));
    Check(dup.Id == img.Id && store.Get(img.Id)!.Png!.SequenceEqual(image.Png));
    Check(Time("deleteImage", () => store.Delete(new[] { img.Id })).Count == 1);
    Check(store.GetThumbnail(img.Id) == null && store.Count(all) == size);
    Time("setRetention", () => { store.SetSetting("retention_days", "3"); return true; });
    const long cutoff = Now - 3 * Day;
    int expected = size == 100 ? 24 : size * 245 / 1000;
    Check(Time("countExpired", () => store.CountExpired(cutoff)) == expected);
    int deleted = Time("cleanExpired", () => ExpireAll(store, cutoff, 500, "expiryBatch"));
    Check(deleted == expected && store.Count(all) == size - expected && store.CountExpired(cutoff) == 0);
    Check(store.Count(new ClipQuery { Filter = ClipFilter.Pinned }) == size / 50);
    Memory["walBeforeMaintenance"] = File.Exists(file + "-wal") ? new FileInfo(file + "-wal").Length : 0;
    Time("maintain", () => { store.Maintain(); return true; });
    Time("close", () => { store.Dispose(); return true; });
    Snapshot("after");
    Memory["closedDb"] = new FileInfo(file).Length;

    // 另取同一份快照复测桌面端每批 128 条。排除 UI 让出的等待，不计入上面的内存快照。
    using var interactive = new ClipStore(PathOf("interactive.db"));
    interactive.SetSetting("retention_days", "3");
    Check(Time("cleanExpired128", () => ExpireAll(interactive, cutoff, 128, "expiryBatch128")) == expected);
    Check(interactive.CountExpired(cutoff) == 0 && interactive.Count(all) == size - expected);
    Time("maintain128", () => { interactive.Maintain(); return true; });
  }

  static int ExpireAll(ClipStore store, long cutoff, int limit, string key)
  {
    int total = 0;
    int batch;
    do
    {
      long start = Stopwatch.GetTimestamp();
      batch = store.Expire(cutoff, limit);
      if (batch > 0) Add(key, 1000.0 * (Stopwatch.GetTimestamp() - start) / Stopwatch.Frequency);
      total += batch;
    } while (batch == limit);
    return total;
  }
}
