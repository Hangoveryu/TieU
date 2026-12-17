using System;
using System.Threading;
using System.Threading.Tasks;

namespace TieU.Input.Tests;

internal static partial class Program
{
  private static async Task AutomationRules()
  {
    var fake = new Fake { Identity = Window(EditorKind.Automation) };
    using var focus = fake.Coordinator();
    var target = (await focus.CaptureAsync())!;
    Check(target.CanPaste && target.Anchor?.Left == 80 && !target.IsCaret, "simulated UIA bounds without native caret");
    Check(await focus.TryPasteAsync(target, 24, () => true) == PasteOutcome.Sent && fake.Sent == 1,
      "same verified UIA runtime identity");
    fake.Inspection = () => Task.FromResult<EditorEvidence?>(Evidence(15));
    Check(await focus.TryPasteAsync(target, 24, () => true) == PasteOutcome.TargetChanged &&
      !target.CanPaste && fake.Sent == 1, "same HWND with different element identity rejected");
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
  }

  private static async Task InspectionBudget()
  {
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
