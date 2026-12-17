using System;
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
    Classification();
    await CaptureRules();
    await PasteRules();
    await AutomationRules();
    await InspectionBudget();
    Console.WriteLine($"PASS managed tests={passed}");
  }

  private static void Check(bool condition, string description)
  {
    if (!condition) throw new InvalidOperationException(description);
    Console.WriteLine("ok " + description);
    passed++;
  }
}
