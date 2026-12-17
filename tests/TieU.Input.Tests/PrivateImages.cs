using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using TieU.Capture;

namespace TieU.Input.Tests;

internal static partial class Program
{
  // A private window station has a real clipboard but cannot route foreground
  // keystrokes. The parent invokes its own Qt paste handler at the send boundary.
  private static async Task<int> PrivateImages()
  {
    string station = VerifyStation();
    string dir = Path.Combine("out", "lab", station + "-images");
    var png = File.ReadAllBytes("assets/tieu-2/icon-256.png");
    var writer = await ClipboardWriter.GetOwnerAsync();
    var system = new WindowsFocusSystem();
    foreach (var name in new[] { "free", "immediate", "reader", "window", "held" })
    {
      string PathFor(string step) => Path.Combine(dir, name + "." + step);
      async Task Wait(string step)
      {
        var clock = Stopwatch.StartNew();
        while (!File.Exists(PathFor(step)))
        {
          if (clock.ElapsedMilliseconds > 5000) throw new TimeoutException(step);
          await Task.Delay(5);
        }
      }

      if (station != VerifyStation()) return 4;
      var fake = new Fake
      {
        Identity = Window(EditorKind.Automation),
        Sequence = () => ClipboardWriter.CurrentSequence,
        Available = system.ClipboardAvailable,
        Clock = () => system.Now
      };
      if (name == "window")
        fake.Inspection = () => Task.FromResult<EditorEvidence?>(WindowEditor.ForWindow(WindowEditor.Match.Text));
      using var coordinator = new FocusCoordinator(fake, fake, Task.Delay);
      var target = (await coordinator.CaptureAsync(true))!;
      fake.Front = ActiveWindow.Self;
      uint sequence = await ClipboardWriter.WriteImageAsync(writer, png, () => true);
      if (sequence == 0) return 5;
      File.WriteAllText(PathFor("ready"), "");
      await Wait("go");
      var watch = Stopwatch.StartNew();
      // Compare with 2.0.2's immediate path under exactly the same reader.
      var outcome = await coordinator.TryPasteAsync(target, sequence, () => true, image: name != "immediate");
      File.WriteAllText(PathFor("tmp"), $"{outcome} {fake.Sent} {watch.ElapsedMilliseconds}");
      File.Move(PathFor("tmp"), PathFor("result"));
      await Wait("done");
    }
    return 0;
  }
}
