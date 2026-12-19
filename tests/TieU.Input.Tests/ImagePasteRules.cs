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
    // A clipboard listener can acquire the lock shortly after activation.
    app.Available = () => app.Now < 1015 || app.Now >= 1190;
    Check(await focus.TryPasteAsync(target, 24, () => true) == PasteOutcome.Sent &&
      app.Now >= 1190 && app.Sent == 1, "wait for the text reader before dispatch");
    var start = app.Now;
    app.Available = () => app.Now - start >= 420;
    Check(await focus.TryPasteAsync(target, 24, () => true, image: true) == PasteOutcome.Sent &&
      app.Now - start >= 420 && app.Sent == 2 && app.Activations == 1, "pinned image waits for a slow reader");
    start = app.Now;
    app.Available = () => false;
    Check(await focus.TryPasteAsync(target, 24, () => true, image: true) == PasteOutcome.ClipboardBusy &&
      app.Now - start is >= 420 and <= 650 && app.Sent == 2, "blocked clipboard bounded, no dispatch");
    start = app.Now;
    Check(await focus.TryPasteAsync(target, 24, () => true) == PasteOutcome.ClipboardBusy &&
      app.Now - start is >= 220 and <= 600 && app.Sent == 2, "pinned text bounded, no dispatch");
    start = app.Now;
    app.Available = () => app.Now - start is (>= 32 and < 38) or >= 180;
    Check(await focus.TryPasteAsync(target, 24, () => true) == PasteOutcome.Sent &&
      app.Now - start >= 180 && app.Sent == 3, "do not dispatch into a brief gap between readers");
    app.Result = PasteOutcome.Unconfirmed;
    app.Available = () => true;
    Check(await focus.TryPasteAsync(target, 24, () => true, image: true) == PasteOutcome.Unconfirmed &&
      app.Sent == 4, "uncertain image delivery must never be retried");

    async Task Disrupt(string label, Action<Fake> change, PasteOutcome expected)
    {
      foreach (bool image in new[] { false, true })
        await Interrupt(image, label, change, expected);
    }

    async Task Interrupt(bool image, string label, Action<Fake> change, PasteOutcome expected)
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
      var result = await active.TryPasteAsync(original, 24, () => true, image);
      Check(result == expected && sys.Sent == 0 && sys.Activations == 1, label + $" (image={image}, {result})");
    }
    await Disrupt("new copy while waiting", f => f.ClipboardSequence++, PasteOutcome.ClipboardChanged);
    await Disrupt("user changed apps", f => f.Front = ActiveWindow.Other, PasteOutcome.TargetChanged);
    await Disrupt("lost focus", f => f.StrictMatch = false, PasteOutcome.TargetChanged);
    await Disrupt("cancelled in wait", f => f.Invalidate!(), PasteOutcome.Cancelled);
    await Disrupt("new modifier", f => f.ModifiersHeld = true, PasteOutcome.ModifiersHeld);
    await Disrupt("stalled timer", f => f.Now += 1500, PasteOutcome.TimedOut);
    await Disrupt("password while waiting", f =>
      f.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence(editable: false)), PasteOutcome.TargetChanged);

    var late = Editor();
    using var coordinator = late.Coordinator();
    var saved = (await coordinator.CaptureAsync())!;
    int reads = 0, probes = 0;
    late.Available = () => ++probes != 2;
    late.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence(++reads == 1 ? 14 : 15));
    Check(await coordinator.TryPasteAsync(saved, 24, () => true) == PasteOutcome.TargetChanged &&
      reads == 2 && late.Sent == 0, "text reader during verification forces another editor check");
    late.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence());
    saved = (await coordinator.CaptureAsync())!;
    reads = probes = 0;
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
    var native = new Fake();
    using var direct = native.Coordinator();
    var edit = (await direct.CaptureAsync())!;
    native.Front = ActiveWindow.Self;
    Check(await direct.TryPasteAsync(edit, 24, () => true) == PasteOutcome.Sent &&
      native.Sent == 1 && native.Now == 1000, "uncontended native text editor stays immediate");

    // Preserve the original image allowance when a held modifier and two
    // Chromium editor checks consume most of the focus budget.
    var browser = new Fake { Identity = new WindowIdentity(new IntPtr(6), new IntPtr(42), 22, 11, 123,
      "Browser", EditorKind.Automation, null, false, chromium: true) };
    using var web = browser.Coordinator();
    var frame = (await web.CaptureAsync())!;
    browser.Front = ActiveWindow.Self;
    browser.ModifiersHeld = true;
    browser.OnPause = _ =>
    {
      if (browser.Now >= 1160) browser.ModifiersHeld = false;
      return Task.CompletedTask;
    };
    browser.Inspection = () => { browser.Now += 89; return Task.FromResult<EditorEvidence?>(Evidence()); };
    Check(await web.TryPasteAsync(frame, 24, () => true, image: true) == PasteOutcome.Sent &&
      browser.Sent == 1, "do not shorten the image deadline for a slow editor");
  }
}
