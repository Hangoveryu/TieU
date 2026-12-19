using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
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
    foreach (var name in new[] { "free", "immediate", "reader", "window", "long-reader", "held",
      "text-free", "text-immediate", "text-reader", "text-window", "text-long-reader", "text-delayed", "text-held" })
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
      bool text = name.StartsWith("text-", StringComparison.Ordinal);
      bool immediate = name is "immediate" or "text-immediate";
      var fake = new Fake
      {
        Identity = Window(EditorKind.Automation),
        Sequence = () => ClipboardWriter.CurrentSequence,
        // The comparison cases model a sender that never checks reader locks.
        Available = immediate ? () => true : system.ClipboardAvailable,
        Clock = () => system.Now
      };
      if (name is "window" or "text-window")
        fake.Inspection = () => Task.FromResult<EditorEvidence?>(WindowEditor.ForWindow(WindowEditor.Match.Text));
      using var coordinator = new FocusCoordinator(fake, fake, Task.Delay);
      var target = (await coordinator.CaptureAsync(true))!;
      fake.Front = immediate ? ActiveWindow.Target : ActiveWindow.Self;
      uint sequence = text
        ? await ClipboardWriter.WriteTextAsync(writer, "贴友合成文字 · " + name, () => true)
        : await ClipboardWriter.WriteImageAsync(writer, png, () => true);
      if (sequence == 0) return 5;
      File.WriteAllText(PathFor("ready"), "");
      await Wait("go");
      // This reader starts after activation, when an immediate probe could still
      // report an idle clipboard. Use a separate thread and a synchronous lock.
      Task? delayed = null;
      if (name == "text-delayed")
      {
        using var started = new ManualResetEventSlim();
        delayed = Task.Run(() =>
        {
          if (station != VerifyStation()) throw new InvalidOperationException("station changed");
          started.Set();
          Thread.Sleep(15);
          if (!Native.OpenClipboard(IntPtr.Zero)) throw new InvalidOperationException("reader failed");
          try { Thread.Sleep(160); }
          finally
          {
            if (!Native.CloseClipboard()) throw new InvalidOperationException("reader lost lock");
          }
        });
        if (!started.Wait(2000)) throw new TimeoutException("reader did not start");
      }
      var watch = Stopwatch.StartNew();
      var outcome = await coordinator.TryPasteAsync(target, sequence, () => true, image: !text && !immediate);
      string dispatch = fake.Sent == 0 ? "none" : !system.ClipboardAvailable() ? "locked" :
        delayed is { IsCompleted: false } ? "early" : "clear";
      File.WriteAllText(PathFor("tmp"), $"{outcome} {fake.Sent} {watch.ElapsedMilliseconds} {dispatch}");
      File.Move(PathFor("tmp"), PathFor("result"));
      if (delayed != null) await delayed;
      await Wait("done");
    }
    return 0;
  }
}
