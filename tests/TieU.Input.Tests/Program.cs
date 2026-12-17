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
      if (args.Length == 1 && args[0] == "--private-images") return PrivateImages().GetAwaiter().GetResult();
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
    await WindowPasteRules();
    await ImagePasteRules();
    await InspectionBudget();
    Console.WriteLine($"PASS managed tests={passed}");
  }

  private static void PlacementAvoidance()
  {
    var work = new Rectangle(0, 0, 1366, 728);
    Rectangle Place(int x, int y) => PanelPlacement.Place(new Point(x, y), work, 414, 544, 96);
    Check(Place(675, 70) == new Rectangle(687, 82, 414, 544), "pointer prefers bottom right");
    Check(Place(1000, 70) == new Rectangle(574, 82, 414, 544), "right edge flips horizontally");
    Check(Place(675, 650) == new Rectangle(687, 94, 414, 544), "bottom edge flips vertically");
    Check(Place(1000, 650) == new Rectangle(574, 94, 414, 544), "bottom right flips both axes");
    Check(Place(675, 350) == new Rectangle(687, 176, 414, 544), "short display stays close on right");
    Check(Place(1365, 767) == new Rectangle(939, 171, 414, 544), "taskbar pointer stays near work edge");
    Check(Place(-30, 40) == new Rectangle(12, 52, 414, 544), "left taskbar uses visible area");
    Check(Place(int.MaxValue, int.MinValue) == new Rectangle(939, 12, 414, 544), "extreme coordinates clamped safely");
    work = new Rectangle(0, 0, 800, 600);
    Check(Place(385, 292).Left == 386, "one remaining pixel still avoids pointer");
    Check(Place(414, 292).Right == 414, "zero spare gap on left avoids pointer");
    var tiny = new Rectangle(int.MinValue, int.MaxValue - 1, 1, 1);
    Check(PanelPlacement.Place(tiny.Location, tiny, 414, 544, 288) == tiny, "single pixel near coordinate limits");

    foreach (uint dpi in new uint[] { 96, 120, 144, 168, 192, 216, 240, 288 })
    {
      int Px(int dip) => (int)Math.Round(dip * dpi / 96d, MidpointRounding.AwayFromZero);
      var monitor = new Rectangle(-Px(1366) - 813, -Px(728) - 22, Px(1366), Px(728));
      var pointer = new Point(monitor.Left + Px(675), monitor.Top + Px(350));
      var panel = PanelPlacement.Place(pointer, monitor, 414, 544, dpi);
      Check(panel.Left == pointer.X + Px(12) && panel.Bottom == monitor.Bottom - Px(8) &&
        panel.Size == new Size(Px(414), Px(544)), $"negative monitor pointer placement at {dpi} DPI");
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
      var pointer = new Point(random.Next(work.Left, work.Right), random.Next(work.Top, work.Bottom));
      double width = random.Next(1, small ? 36 : 900) + .5;
      double height = random.Next(1, small ? 36 : 1050) + .5;
      uint dpi = scales[i % scales.Length];
      var panel = PanelPlacement.Place(pointer, work, width, height, dpi);
      if (panel.Width <= 0 || panel.Height <= 0 || !work.Contains(panel)) throw new Exception($"work area {i}");
      bool Avoids(int x, int y) => !new Rectangle(x, y, panel.Width, panel.Height).Contains(pointer);
      int lastX = work.Right - panel.Width, lastY = work.Bottom - panel.Height;
      bool canAvoid = Avoids(work.Left, work.Top) || Avoids(lastX, work.Top) ||
        Avoids(work.Left, lastY) || Avoids(lastX, lastY);
      if (small)
      {
        // 独立枚举小屏上的所有合法位置，验证边距只在必要时让位。
        bool any = false;
        for (int y = work.Top; y <= lastY; y++)
          for (int x = work.Left; x <= lastX; x++) any |= Avoids(x, y);
        if (canAvoid != any) throw new Exception($"incorrect edge criterion {i}");
      }
      if (panel.Contains(pointer) == canAvoid) throw new Exception($"avoidable pointer overlap {i}");
      if (canAvoid) avoidable++;

      var delta = new Point(-7211, 3784);
      work.Offset(delta);
      pointer.Offset(delta);
      panel.Offset(delta);
      if (PanelPlacement.Place(pointer, work, width, height, dpi) != panel)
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
