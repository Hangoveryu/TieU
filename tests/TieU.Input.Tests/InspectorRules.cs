using System;
using System.Threading;
using System.Threading.Tasks;

namespace TieU.Input.Tests;

internal static partial class Program
{
  private static async Task AutomationRules()
  {
    var box = new System.Drawing.Rectangle(-360, 120, 260, 80);
    Check(EditorInspector.CaretBounds(new System.Windows.Rect(-302, 121, 0, 22), box) ==
      new System.Drawing.Rectangle(-302, 121, 1, 22), "zero-width UIA caret at negative x");
    Check(EditorInspector.CaretBounds(new System.Windows.Rect(-302.6, 121.1, 1, 22), box) ==
      new System.Drawing.Rectangle(-303, 121, 2, 23), "fractional bounds rounded outward");
    Check(EditorInspector.CaretBounds(new System.Windows.Rect(-302, 121, 20, 22), box) == null &&
      EditorInspector.CaretBounds(new System.Windows.Rect(-302, 121, 1, 800), box) == null &&
      EditorInspector.CaretBounds(new System.Windows.Rect(0, 0, 1, 22), box) == null &&
      EditorInspector.CaretBounds(System.Windows.Rect.Empty, box) == null, "no remote or selection-sized caret");
    var fake = new Fake { Identity = Window(EditorKind.Automation) };
    using var focus = fake.Coordinator();
    var target = (await focus.CaptureAsync())!;
    Check(target.CanPaste && target.Anchor?.Left == 80 && !target.IsCaret, "simulated UIA bounds without native caret");
    Check(await focus.TryPasteAsync(target, 24, () => true) == PasteOutcome.Sent && fake.Sent == 1,
      "same verified UIA runtime identity");
    fake.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence(15));
    Check(await focus.TryPasteAsync(target, 24, () => true) == PasteOutcome.TargetChanged &&
      !target.CanPaste && fake.Sent == 1, "same HWND with different element identity rejected");
    var caret = new System.Drawing.Rectangle(-302, 121, 1, 22);
    fake.Inspection = () => Task.FromResult<EditorEvidence?>(new EditorEvidence(new[] { 80 }, 7, box, true, caret));
    var withPoint = (await focus.CaptureAsync())!;
    Check(withPoint.CanPaste && withPoint.Anchor == caret && withPoint.IsCaret, "trusted UIA caret beats element bounds");
    fake.Inspection = () => Task.FromResult<EditorEvidence?>(new EditorEvidence(new[] { 80 }, 7, box, false, caret));
    var onlyBounds = (await focus.CaptureAsync())!;
    Check(!onlyBounds.CanPaste && onlyBounds.Anchor == box && !onlyBounds.IsCaret, "untrusted editor only positions");
    fake.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence(editable: false));
    var protectedTarget = (await focus.CaptureAsync())!;
    Check(!protectedTarget.CanPaste && protectedTarget.Anchor?.Left == 80, "blocked evidence can only position the panel");
    fake.Inspection = () => Task.FromResult<EditorEvidence?>(new EditorEvidence(Array.Empty<int>(), 7, null, true));
    Check((await focus.CaptureAsync())?.CanPaste == false, "empty runtime identity cannot authorize delivery");
    fake.Inspection = () => { fake.Now += 100; return Task.FromResult<EditorEvidence?>(Evidence()); };
    Check((await focus.CaptureAsync())?.CanPaste == false, "capture deadline independently checked");
    fake.Inspection = () => Task.FromResult<EditorEvidence?>(null);
    Check((await focus.CaptureAsync())?.CanPaste == false, "missing evidence is copy only");

    var late = new TaskCompletionSource<EditorEvidence?>(TaskCreationOptions.RunContinuationsAsynchronously);
    fake.Inspection = () => late.Task;
    var stale = focus.CaptureAsync();
    fake.Identity = Window(id: 3);
    var latest = (await focus.CaptureAsync())!;
    late.SetResult(Evidence());
    Check(await stale == null && latest.CanPaste, "late evidence cannot override latest panel");

    fake.Identity = Window(EditorKind.Automation);
    fake.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence());
    var original = (await focus.CaptureAsync())!;
    fake.Inspection = () => { fake.Front = ActiveWindow.Other; return Task.FromResult<EditorEvidence?>(Evidence()); };
    Check(await focus.TryPasteAsync(original, 24, () => true) == PasteOutcome.TargetChanged &&
      fake.Sent == 1, "foreground changed during element verification");
    fake.Front = ActiveWindow.Target;
    fake.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence());
    var beforeExpiry = (await focus.CaptureAsync())!;
    fake.Inspection = () => { fake.Now += 600; return Task.FromResult<EditorEvidence?>(Evidence()); };
    Check(await focus.TryPasteAsync(beforeExpiry, 24, () => true) == PasteOutcome.TimedOut &&
      fake.Sent == 1, "late paste evidence cannot send");

    fake.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence());
    var live = (await focus.CaptureAsync())!;
    var queued = new TaskCompletionSource<EditorEvidence?>(TaskCreationOptions.RunContinuationsAsynchronously);
    fake.Inspection = () => queued.Task;
    var sending = focus.TryPasteAsync(live, 24, () => true);
    fake.Invalidate!();
    queued.SetResult(Evidence());
    Check(await sending == PasteOutcome.Cancelled && fake.Sent == 1 && !live.CanPaste,
      "hook revoked session during asynchronous paste check");
    await ChromiumRules();
  }

  private static async Task ChromiumRules()
  {
    var web = new Fake
    {
      Identity = new WindowIdentity(new IntPtr(1), new IntPtr(7), 4, 7, 25, "chrome",
        EditorKind.Automation, null, false, chromium: true)
    };
    int reads = 0;
    web.Inspection = () => Task.FromResult(++reads == 1 ? null : Evidence());
    using var focus = web.Coordinator();
    var first = (await focus.CaptureAsync())!;
    Check(first.CanPaste && reads == 2, "browser retries one missing first result");
    Check(await focus.TryPasteAsync(first, 24, () => true) == PasteOutcome.Sent &&
      web.Sent == 1 && reads == 4, "browser requires two agreeing readings");
    web.OnPause = ms =>
    {
      web.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence(editable: false));
      return Task.CompletedTask;
    };
    Check(await focus.TryPasteAsync(first, 24, () => true) == PasteOutcome.TargetChanged &&
      web.Sent == 1, "delayed password or readonly update blocks dispatch");
    reads = 0;
    web.Inspection = () => { reads++; return Task.FromResult<EditorEvidence?>(Evidence(editable: false)); };
    Check((await focus.CaptureAsync())?.CanPaste == false && reads == 1, "no retry of protected editor");
    web.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence());
    var second = (await focus.CaptureAsync())!;
    web.OnPause = ms => { web.ClipboardSequence++; return Task.CompletedTask; };
    Check(await focus.TryPasteAsync(second, 24, () => true) == PasteOutcome.ClipboardChanged &&
      web.Sent == 1, "new copy while waiting prevents delivery");
    web.OnPause = ms => { focus.Cancel(); return Task.CompletedTask; };
    var third = (await focus.CaptureAsync())!;
    Check(await focus.TryPasteAsync(third, 25, () => true) == PasteOutcome.Cancelled &&
      web.Sent == 1, "browser cancellation cannot send after returning");
  }

  private static async Task InspectionBudget()
  {
    using var startup = new ManualResetEventSlim();
    using var wait = new ManualResetEventSlim();
    int visits = 0;
    using var first = new EditorInspector(request =>
    {
      if (request == null) { startup.Set(); wait.Wait(1200); return null; }
      Interlocked.Increment(ref visits);
      return Evidence();
    });
    first.WarmUp();
    Check(startup.Wait(800), "startup in progress");
    var warm = first.InspectAsync(Window(EditorKind.Automation), 900, CancellationToken.None);
    Check(!warm.IsCompleted && visits == 0, "first editor stays within initialization deadline");
    wait.Set();
    Check((await warm)?.Trusted == true && visits == 1, "first lookup follows warm-up");
    // 只用手工阻塞的替身，不调用系统 UI Automation 或访问外部窗口。
    using var entered = new ManualResetEventSlim(false);
    using var release = new ManualResetEventSlim(false);
    using var returned = new ManualResetEventSlim(false);
    int calls = 0;
    using var inspector = new EditorInspector(_ =>
    {
      Interlocked.Increment(ref calls);
      entered.Set();
      release.Wait(2000);
      returned.Set();
      return Evidence();
    });
    var identity = Window(EditorKind.Automation);
    var timeout = await inspector.InspectAsync(identity, 20, CancellationToken.None);
    Check(timeout == null && entered.Wait(500), "provider deadline drops blocked result");
    for (int i = 0; i < 20; i++)
      if (await inspector.InspectAsync(identity, 100, CancellationToken.None) != null) throw new Exception("provider backlog");
    Check(calls == 1, "no extra calls queued behind slow provider");
    release.Set();
    Check(returned.Wait(500), "blocked provider released");
    EditorEvidence? recovered = null;
    for (int retry = 0; retry < 20 && recovered == null; retry++)
    {
      await Task.Delay(5);
      recovered = await inspector.InspectAsync(identity, 500, CancellationToken.None);
    }
    Check(recovered?.Trusted == true && calls == 2, "one worker slot becomes reusable");
    using var failed = new EditorInspector(_ => throw new InvalidOperationException("fixture rejection"));
    Check(await failed.InspectAsync(identity, 500, CancellationToken.None) == null, "provider exceptions do not escape");
    using var stopped = new CancellationTokenSource();
    stopped.Cancel();
    Check(await inspector.InspectAsync(identity, 500, stopped.Token) == null && calls == 2, "cancelled provider does not start");
    using var apartment = new EditorInspector(_ => Evidence(editable: Thread.CurrentThread.GetApartmentState() == ApartmentState.MTA));
    Check((await apartment.InspectAsync(identity, 500, CancellationToken.None))?.Trusted == true, "evidence worker uses MTA");
  }
}
