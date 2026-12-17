using System;
using System.Drawing;
using System.Threading;
using System.Threading.Tasks;

namespace TieU.Input.Tests;

internal static partial class Program
{
  private static WindowIdentity Window(EditorKind kind = EditorKind.NativeEdit, int id = 1) =>
    new(new IntPtr(id), new IntPtr(100 + id), 4, 7, 25, "Synthetic",
      kind, kind == EditorKind.Automation ? null : new Rectangle(20, 40, 2, 15), kind == EditorKind.NativeEdit);

  private static EditorEvidence Evidence(int id = 14, bool editable = true) =>
    new(new[] { 99, id }, 7, new Rectangle(80, 160, 240, 48), editable);

  private sealed class Lease(Action release) : IDisposable
  {
    public void Dispose() => release();
  }

  // 没有任何真实系统入口。每次等待都推进虚拟时钟，允许在指定步骤切换状态。
  private sealed class Fake : IFocusSystem, IEditorInspector
  {
    internal WindowIdentity? Identity = Window();
    internal Action? Invalidate;
    internal bool MissingWatch { get; set; }
    internal bool Valid = true;
    internal bool StrictMatch = true;
    internal bool AllowActivation = true;
    internal RestoredFocus Restored = RestoredFocus.Exact;
    internal bool Stall { get; set; }
    internal int Activations, Sent, Warmed;
    internal Func<uint>? Sequence { get; set; }
    internal Func<bool>? Available { get; set; }
    public bool ClipboardAvailable() => Available?.Invoke() ?? true;
    private uint sequence = 24;
    internal ActiveWindow Front = ActiveWindow.Target;
    internal PasteOutcome Result = PasteOutcome.Sent;
    internal Func<Task<EditorEvidence?>> Inspection = () => Task.FromResult<EditorEvidence?>(Evidence());
    internal Func<int, Task>? OnPause { get; set; }
    internal Action? BeforeMatch { get; set; }
    public uint ClipboardSequence { get => Sequence?.Invoke() ?? sequence; set => sequence = value; }
    public bool ModifiersHeld { get; set; }
    internal Func<long>? Clock { get; set; }
    private long now = 1000;
    public long Now { get => Clock?.Invoke() ?? now; set => now = value; }
    public WindowIdentity? Capture() => Identity;
    public IDisposable? Watch(WindowIdentity identity, Action revoke)
    {
      if (MissingWatch) return null;
      Invalidate = revoke;
      return new Lease(() => Invalidate = null);
    }
    public ActiveWindow Foreground(WindowIdentity target) => Front;
    public RestoredFocus ReadFocus(WindowIdentity target) => Restored;
    public bool Matches(WindowIdentity target, bool requireFocus)
    {
      BeforeMatch?.Invoke();
      return Valid && (!requireFocus || StrictMatch);
    }
    public bool Activate(WindowIdentity target)
    {
      Activations++;
      if (AllowActivation && !Stall) Front = ActiveWindow.Target;
      return AllowActivation;
    }
    public PasteOutcome Send(WindowIdentity target, uint sequence, uint timeoutMs)
    {
      if (Front != ActiveWindow.Target || ModifiersHeld || sequence != ClipboardSequence || !Valid ||
          !StrictMatch || timeoutMs == 0 || timeoutMs > 110) throw new InvalidOperationException("unguarded send");
      Sent++;
      return Result;
    }
    public void WarmUp() => Warmed++;
    public Task<EditorEvidence?> InspectAsync(WindowIdentity target, int budgetMs, CancellationToken cancellation) => Inspection();
    public void Dispose() { }

    internal FocusCoordinator Coordinator() => new(this, this, time =>
    {
      Now += time;
      return OnPause?.Invoke(time) ?? Task.CompletedTask;
    });
  }

  private static async Task CaptureRules()
  {
    var fake = new Fake();
    using var focus = fake.Coordinator();
    int signalled = 0;
    focus.TargetInvalidated += () => signalled++;
    focus.WarmUp();
    Check(fake.Warmed == 1 && fake.Invalidate == null, "warm-up does not acquire a target");
    var first = (await focus.CaptureAsync())!;
    var oldHandler = fake.Invalidate!;
    Check(first.CanPaste && first.IsCaret && first.Anchor?.Y == 40 && first.ProcessName == "Synthetic",
      "captured identity and physical caret");
    fake.Identity = Window(id: 2);
    var second = (await focus.CaptureAsync())!;
    oldHandler();
    Check(!first.CanPaste && second.CanPaste && second.Window == new IntPtr(2), "stale hook cannot invalidate fresh capture");
    Check(await focus.TryPasteAsync(first, 24, () => true) == PasteOutcome.Cancelled && fake.Sent == 0,
      "stale window cannot send");
    fake.Invalidate!();
    fake.Front = ActiveWindow.Self;
    Check(!second.CanPaste && signalled == 1 && await focus.TryPasteAsync(second, 24, () => true) == PasteOutcome.Cancelled &&
      fake.Activations == 0, "returning to pinned panel cannot revive old target");
    fake.Front = ActiveWindow.Target;
    fake.Identity = Window(EditorKind.None);
    var hint = (await focus.CaptureAsync())!;
    Check(!hint.CanPaste && hint.Anchor != null, "geometry alone is not permission");
    fake.Identity = null;
    Check(await focus.CaptureAsync() == null, "no target");
    fake.Identity = Window();
    fake.MissingWatch = true;
    Check((await focus.CaptureAsync())?.CanPaste == false, "missing invalidation hook prevents paste");
    fake.MissingWatch = false;
    fake.Front = ActiveWindow.Other;
    Check((await focus.CaptureAsync())?.CanPaste == false, "foreground changed during capture");
    fake.Front = ActiveWindow.Target;
    var valid = (await focus.CaptureAsync())!;
    focus.Cancel();
    focus.Cancel();
    Check(!valid.CanPaste && fake.Invalidate == null, "cancellation releases hook");
    focus.Dispose();
    Check(await focus.CaptureAsync() == null && fake.Invalidate == null, "disposed coordinator refuses capture");
  }

  private static async Task PasteRules()
  {
    async Task Deny(string label, Action<Fake> change, PasteOutcome expected, int activates = 0)
    {
      var fake = new Fake();
      using var coordinator = fake.Coordinator();
      var target = (await coordinator.CaptureAsync())!;
      fake.Front = ActiveWindow.Self;
      change(fake);
      var actual = await coordinator.TryPasteAsync(target, 24, () => true);
      Check(actual == expected && fake.Sent == 0 && fake.Activations == activates, label + $" ({actual})");
    }

    await Deny("unrelated foreground", f => f.Front = ActiveWindow.Other, PasteOutcome.TargetChanged);
    await Deny("clipboard overwritten", f => f.ClipboardSequence++, PasteOutcome.ClipboardChanged);
    await Deny("deadline reached", f => f.Now += 90000, PasteOutcome.TimedOut);
    await Deny("process birth or control changed", f => f.Valid = false, PasteOutcome.TargetChanged);
    await Deny("held modifier timeout", f => f.ModifiersHeld = true, PasteOutcome.ModifiersHeld);
    await Deny("OS refused restore", f => f.AllowActivation = false, PasteOutcome.Blocked, 1);
    await Deny("activation deadline", f => f.Stall = true, PasteOutcome.TimedOut, 1);
    await Deny("active window never recovered focus", f => f.Restored = RestoredFocus.Pending, PasteOutcome.TimedOut, 1);
    await Deny("different edit after activation", f => f.Restored = RestoredFocus.Different, PasteOutcome.TargetChanged, 1);
    await Deny("focus not returned to same control", f => f.StrictMatch = false, PasteOutcome.TargetChanged, 1);
    await Deny("sequence changed during verification", f => f.BeforeMatch = () => f.ClipboardSequence++, PasteOutcome.ClipboardChanged);
    await Deny("clipboard changed after activation", f => f.BeforeMatch = () =>
    {
      if (f.Front == ActiveWindow.Target) f.ClipboardSequence++;
    }, PasteOutcome.ClipboardChanged, 1);
    await Deny("another app focused while waiting", f =>
    {
      f.ModifiersHeld = true;
      f.OnPause = _ => { f.Front = ActiveWindow.Other; return Task.CompletedTask; };
    }, PasteOutcome.TargetChanged);
    await Deny("modifier pressed before dispatch", f => f.BeforeMatch = () =>
    {
      if (f.Front == ActiveWindow.Target) f.ModifiersHeld = true;
    }, PasteOutcome.ModifiersHeld, 1);

    var sys = new Fake();
    using var focus = sys.Coordinator();
    var target = (await focus.CaptureAsync())!;
    sys.Front = ActiveWindow.Self;
    Check(await focus.TryPasteAsync(target, 24, () => false) == PasteOutcome.Cancelled &&
      sys.Activations == 0 && sys.Sent == 0, "cancelled panel operation");
    Check(await focus.TryPasteAsync(target, 0, () => true) == PasteOutcome.ClipboardChanged, "unknown clipboard sequence");
    var returning = new Fake { Restored = RestoredFocus.Pending };
    using var slow = returning.Coordinator();
    var same = (await slow.CaptureAsync())!;
    returning.Front = ActiveWindow.Self;
    returning.OnPause = _ => { returning.Restored = RestoredFocus.Exact; return Task.CompletedTask; };
    Check(await slow.TryPasteAsync(same, 24, () => true) == PasteOutcome.Sent &&
      returning.Sent == 1 && returning.Activations == 1, "wait for pending focus without repeating activation");
    sys.ModifiersHeld = true;
    sys.OnPause = _ => { sys.ModifiersHeld = false; return Task.CompletedTask; };
    sys.Now += 89000;
    Check(await focus.TryPasteAsync(target, 24, () => true) == PasteOutcome.Sent && sys.Sent == 1 && sys.Activations == 1,
      "release modifiers then restore and send once");
    sys.Now += 3000;
    sys.ClipboardSequence++;
    Check(target.CanPaste && await focus.TryPasteAsync(target, 25, () => true) == PasteOutcome.Sent &&
      sys.Sent == 2 && sys.Activations == 1, "second pinned action renews valid target without extra restore");
    sys.Result = PasteOutcome.Unconfirmed;
    Check(await focus.TryPasteAsync(target, 25, () => true) == PasteOutcome.Unconfirmed && sys.Sent == 3 &&
      !target.CanPaste, "unconfirmed transport is never retried");
    sys.Result = PasteOutcome.Sent;
    var another = (await focus.CaptureAsync())!;
    bool valid = true;
    sys.BeforeMatch = () => valid = false;
    Check(await focus.TryPasteAsync(another, 25, () => valid) == PasteOutcome.Cancelled &&
      sys.Sent == 3, "panel operation cancelled during validation");
    sys.BeforeMatch = null;
    sys.ModifiersHeld = true;
    var suspended = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    sys.OnPause = _ => suspended.Task;
    var pending = focus.TryPasteAsync(another, 25, () => true);
    Check(await focus.TryPasteAsync(another, 25, () => true) == PasteOutcome.Busy, "reentrant click blocked");
    focus.Cancel();
    suspended.SetResult(true);
    Check(await pending == PasteOutcome.Cancelled && sys.Sent == 3, "cancel while waiting never resumes delivery");
  }
}
