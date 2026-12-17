using System;
using System.Threading.Tasks;

namespace TieU.Input.Tests;

internal static partial class Program
{
  private static async Task ImagePasteRules()
  {
    static Fake Editor() => new() { Identity = Window(EditorKind.Automation) };
    var app = Editor();
    using var focus = app.Coordinator();
    var target = (await focus.CaptureAsync(true))!;
    app.Front = ActiveWindow.Self;
    app.Available = () => throw new InvalidOperationException("text inspected the image lock");
    Check(await focus.TryPasteAsync(target, 24, () => true) == PasteOutcome.Sent &&
      app.Now == 1000 && app.Sent == 1, "text dispatch unchanged");
    app.Available = () => app.Now >= 1190;
    Check(await focus.TryPasteAsync(target, 24, () => true, image: true) == PasteOutcome.Sent &&
      app.Now >= 1190 && app.Sent == 2 && app.Activations == 1, "pinned image waits for reader");
    var start = app.Now;
    app.Available = () => false;
    Check(await focus.TryPasteAsync(target, 24, () => true, image: true) == PasteOutcome.ClipboardBusy &&
      app.Now - start == 350 && app.Sent == 2, "blocked clipboard bounded, no dispatch");
    app.Result = PasteOutcome.Unconfirmed;
    app.Available = () => true;
    Check(await focus.TryPasteAsync(target, 24, () => true, image: true) == PasteOutcome.Unconfirmed &&
      app.Sent == 3, "uncertain image delivery must never be retried");

    async Task Disrupt(string label, Action<Fake> change, PasteOutcome expected)
    {
      var sys = Editor();
      using var active = sys.Coordinator();
      var original = (await active.CaptureAsync(true))!;
      sys.Front = ActiveWindow.Self;
      sys.Available = () => sys.Now > 1110;
      sys.OnPause = ms =>
      {
        if (ms == 16) change(sys);
        return Task.CompletedTask;
      };
      var result = await active.TryPasteAsync(original, 24, () => true, image: true);
      Check(result == expected && sys.Sent == 0 && sys.Activations == 1, label + $" ({result})");
    }
    await Disrupt("new copy while waiting", f => f.ClipboardSequence++, PasteOutcome.ClipboardChanged);
    await Disrupt("user changed apps", f => f.Front = ActiveWindow.Other, PasteOutcome.TargetChanged);
    await Disrupt("lost focus", f => f.StrictMatch = false, PasteOutcome.TargetChanged);
    await Disrupt("cancelled in wait", f => f.Invalidate!(), PasteOutcome.Cancelled);
    await Disrupt("new modifier", f => f.ModifiersHeld = true, PasteOutcome.ModifiersHeld);
    await Disrupt("password while waiting", f =>
      f.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence(editable: false)), PasteOutcome.TargetChanged);

    var late = Editor();
    using var coordinator = late.Coordinator();
    var saved = (await coordinator.CaptureAsync())!;
    int reads = 0, probes = 0;
    late.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence(++reads == 1 ? 14 : 15));
    late.Available = () => ++probes != 2;
    Check(await coordinator.TryPasteAsync(saved, 24, () => true, image: true) == PasteOutcome.TargetChanged &&
      reads == 2 && late.Sent == 0, "reader appearing during verification forces another editor check");
    late.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence());
    saved = (await coordinator.CaptureAsync())!;
    late.Available = () => { late.ClipboardSequence++; return true; };
    Check(await coordinator.TryPasteAsync(saved, 24, () => true, image: true) == PasteOutcome.ClipboardChanged &&
      late.Sent == 0, "sequence guard after lock probe");
    late.Identity = new WindowIdentity(new IntPtr(1), new IntPtr(2), 1, 1, 1, "Plain",
      EditorKind.NativeEdit, null, false, textOnly: true);
    saved = (await coordinator.CaptureAsync())!;
    Check(await coordinator.TryPasteAsync(saved, 24, () => true, image: true) == PasteOutcome.Blocked &&
      late.Sent == 0, "plain text edit cannot receive image");
  }
}
