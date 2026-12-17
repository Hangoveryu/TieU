using System;
using System.Drawing;
using System.Threading.Tasks;

namespace TieU.Input.Tests;

internal static partial class Program
{
  private static int passed;

  [STAThread]
  public static int Main(string[] args)
  {
    try
    {
      if (args.Length == 1 && args[0] == "--private") return PrivateStation();
      if (args.Length == 1 && args[0] == "--private-notepad") return PrivateNotepad();
      if (args.Length == 1 && args[0] == "--editor-focus") return EditorProbe();
      if (args.Length != 0) return 2;
      ManagedChecks().GetAwaiter().GetResult();
      return 0;
    }
    catch (Exception ex)
    {
      Console.Error.WriteLine($"FAIL {ex.GetType().Name} {ex.Message}");
      return 1;
    }
  }

  private static async Task ManagedChecks()
  {
    Shortcuts();
    Geometry();
    PlacementAvoidance();
    Classification();
    await CaptureRules();
    await PasteRules();
    await AutomationRules();
    await InspectionBudget();
    Console.WriteLine($"PASS managed tests={passed}");
  }

  private static void PlacementAvoidance()
  {
    var work = new Rectangle(0, 0, 1366, 728);
    Rectangle Place(int x, int y) => PanelPlacement.Place(new Rectangle(x, y, 2, 19), work, 414, 544, 96);
    var middle = Place(675, 350);
    Check(middle == new Rectangle(685, 176, 414, 544), $"short monitor uses free right side, got {middle}");
    Check(Place(1000, 350) == new Rectangle(578, 176, 414, 544), "left side avoids right edge");
    Check(Place(675, 70).Top == 97 && Place(675, 650).Top == 98, "vertical sides take priority");
    Check(PanelPlacement.Place(new Rectangle(760, 600, 2, 19), new Rectangle(0, 0, 1600, 1350),
      414, 544, 96).Top == 627, "below preferred when all four sides fit");
    Check(PanelPlacement.Place(new Rectangle(-100, 350, 700, 19), work, 414, 544, 96).Left == 608,
      "partly visible anchor stays usable");
    var fallback = PanelPlacement.Place(null, work, 414, 544, 96);
    foreach (var invalid in new[] {
      new Rectangle(-1920, 0, 2, 19), new Rectangle(150, -19, 5, 19),
      new Rectangle(200, 350, 0, 19), new Rectangle(int.MaxValue - 1, 0, 8, 1),
      new Rectangle(0, int.MaxValue - 1, 2, 19)
    })
      Check(PanelPlacement.Place(invalid, work, 414, 544, 96) == fallback,
        $"detached or invalid anchor uses safe fallback {invalid}");
    work = new Rectangle(0, 0, 800, 600);
    Check(Place(384, 292).Left == 386 && Place(384, 292).Right == 800, "zero spare gap still avoids caret");
    Check(Place(372, 292).Left == 380, "split reduced gap with outer edge");
    var covered = PanelPlacement.Place(new Rectangle(40, 30, 300, 300),
      new Rectangle(0, 0, 500, 400), 400, 300, 96);
    Check(covered == new Rectangle(100, 100, 400, 300), "unavoidable overlap minimized on both axes");
    var tiny = new Rectangle(int.MinValue, int.MaxValue - 1, 1, 1);
    Check(PanelPlacement.Place(tiny, tiny, 414, 544, 288) == tiny, "single pixel near coordinate limits");

    foreach (uint dpi in new uint[] { 96, 120, 144, 168, 192, 216, 240, 288 })
    {
      int Px(int dip) => (int)Math.Round(dip * dpi / 96d, MidpointRounding.AwayFromZero);
      var monitor = new Rectangle(-Px(1366) - 813, -Px(728) - 22, Px(1366), Px(728));
      var caret = new Rectangle(monitor.Left + Px(675), monitor.Top + Px(350), Px(2), Px(19));
      var panel = PanelPlacement.Place(caret, monitor, 414, 544, dpi);
      Check(panel.Left == caret.Right + Px(8) && panel.Bottom == monitor.Bottom - Px(8) &&
        panel.Size == new Size(Px(414), Px(544)), $"negative monitor side placement at {dpi} DPI");
    }
    CheckMinimumOverlap();
  }

  private static void CheckMinimumOverlap()
  {
    var random = new Random(719513);
    uint[] scales = { 48, 72, 96, 120, 144, 168, 192, 216, 240, 288, 384, 960 };
    int avoidable = 0;
    for (int i = 0; i < 24000; i++)
    {
      bool small = i < 1200;
      var work = new Rectangle(random.Next(-5000, 5000), random.Next(-3200, 3200),
        random.Next(1, small ? 64 : 4097), random.Next(1, small ? 64 : 2401));
      var anchor = new Rectangle(random.Next(work.Left, work.Right), random.Next(work.Top, work.Bottom),
        i % 3 == 0 ? 2 : random.Next(1, work.Width + 5), i % 3 == 0 ? 18 : random.Next(1, work.Height + 5));
      double width = random.Next(1, small ? 36 : 900) + .5;
      double height = random.Next(1, small ? 36 : 1050) + .5;
      uint dpi = scales[i % scales.Length];
      var panel = PanelPlacement.Place(anchor, work, width, height, dpi);
      if (panel.Width <= 0 || panel.Height <= 0 || !work.Contains(panel)) throw new Exception($"work area {i}");
      long Area(int x, int y)
      {
        var overlap = Rectangle.Intersect(new Rectangle(x, y, panel.Width, panel.Height), anchor);
        return (long)overlap.Width * overlap.Height;
      }
      int lastX = work.Right - panel.Width, lastY = work.Bottom - panel.Height;
      long best = Math.Min(Math.Min(Area(work.Left, work.Top), Area(lastX, work.Top)),
        Math.Min(Area(work.Left, lastY), Area(lastX, lastY)));
      // 小区域逐像素枚举，独立核对完整搜索空间，不预设候选方向。
      if (small)
        for (int y = work.Top; y <= lastY; y++)
          for (int x = work.Left; x <= lastX; x++) best = Math.Min(best, Area(x, y));
      if (Area(panel.Left, panel.Top) != best) throw new Exception($"avoidable overlap {i}");
      if (best == 0) avoidable++;

      var delta = new Point(-7211, 3784);
      work.Offset(delta);
      anchor.Offset(delta);
      panel.Offset(delta);
      if (PanelPlacement.Place(anchor, work, width, height, dpi) != panel)
        throw new Exception($"monitor origin changed result {i}");
    }
    Check(avoidable > 0 && avoidable < 24000,
      $"24000 minimum-overlap placements including 1200 exhaustive, {avoidable} unobstructed");
  }

  private static void Check(bool condition, string description)
  {
    if (!condition) throw new InvalidOperationException(description);
    Console.WriteLine("ok " + description);
    passed++;
  }
}
