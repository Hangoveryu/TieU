using System;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace TieU.Input;

public sealed class FocusCoordinator : IDisposable
{
  private const int CaptureBudgetMs = 92;
  private const int AccessibilitySettleMs = 96;
  private const int PasteBudgetMs = 430;
  private const int ImageSettleMs = 110;
  private const int ImageBudgetMs = 350; // Includes settling and the existing allowance for slower editors.
  private const int ReaderBudgetMs = 500;
  private const int ReaderPollMs = 16;
  private const int LifetimeMs = 90000;
  private readonly Dispatcher? dispatcher;
  private readonly OwnerThread owner;
  private readonly DispatcherTimer? expiry;
  private readonly Func<int, Task> pause;
  private readonly IFocusSystem system;
  private readonly IEditorInspector inspector;
  private readonly IEditorInspector windowProbe;
  private CancellationTokenSource? session;
  private FocusTarget? current;
  private IDisposable? watch;
  private bool disposed;
  private bool posting;

  public event Action? TargetInvalidated;

  public FocusCoordinator() : this(new WindowsFocusSystem(), new EditorInspector(), Task.Delay,
    Dispatcher.CurrentDispatcher, EditorInspector.WindowProbe()) { }

  internal FocusCoordinator(IFocusSystem system, IEditorInspector inspector, Func<int, Task> pause,
    Dispatcher? dispatcher = null, IEditorInspector? windowProbe = null)
  {
    this.system = system;
    this.inspector = inspector;
    this.windowProbe = windowProbe ?? inspector;
    this.pause = pause;
    this.dispatcher = dispatcher;
    owner = new OwnerThread(dispatcher);
    if (dispatcher == null) return;
    expiry = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
    {
      Interval = TimeSpan.FromMilliseconds(LifetimeMs)
    };
    expiry.Tick += Expired;
  }

  public void WarmUp()
  {
    dispatcher?.VerifyAccess();
    if (!disposed) inspector.WarmUp();
  }

  public async Task<FocusTarget?> CaptureAsync(bool allowWindowPaste = false)
  {
    dispatcher?.VerifyAccess();
    Cancel();
    if (disposed) return null;
    long deadline = system.Now + CaptureBudgetMs;
    var identity = system.Capture();
    if (identity == null) return null;
    if (allowWindowPaste && identity.Kind == EditorKind.Automation && (!identity.Chromium || identity.Embedded))
      identity = identity.WithCompatibility();
    var target = new FocusTarget(identity, () => system.Now);
    current = target;
    if (identity.Kind == EditorKind.None) return target;

    session = new CancellationTokenSource();
    var token = session.Token;
    var pending = system.Watch(identity, () => Invalidate(target));
    if (current != target || token.IsCancellationRequested)
    {
      pending?.Dispose();
      return null;
    }
    watch = pending;
    if (watch == null || system.Foreground(identity) != ActiveWindow.Target)
      return LocationOnly(target);

    if (identity.Kind == EditorKind.Automation)
    {
      int available = (int)Math.Max(0, deadline - system.Now);
      var evidence = await inspector.InspectAsync(identity, available, token);
      await owner;
      if (token.IsCancellationRequested || current != target) return null;
      // On first contact Chromium may still be constructing its accessibility
      // tree. Only retry a missing result, never a rejected editor.
      if (identity.Chromium && evidence == null && deadline - system.Now >= 29 &&
          system.Foreground(identity) == ActiveWindow.Target && system.Matches(identity, true))
      {
        await pause(12);
        await owner;
        if (token.IsCancellationRequested || current != target) return null;
        available = (int)Math.Max(0, deadline - system.Now);
        evidence = await inspector.InspectAsync(identity, available, token);
        await owner;
        if (token.IsCancellationRequested || current != target) return null;
      }
      if (evidence == EditorEvidence.ProviderBusy && identity.AllowWindow)
      {
        // The panel never waits indefinitely for a renderer. This marks the
        // original window as a candidate, not permission to send to it.
        target.AwaitingWindow = true;
      }
      else
      {
        if (system.Now >= deadline || evidence == null) return LocationOnly(target);
        if (target.Anchor == null) target.Anchor = evidence.Bounds;
        if (!evidence.Trusted || (evidence.WindowOnly && !identity.AllowWindow)) return LocationOnly(target);
        if (!identity.IsCaret && evidence.Caret.HasValue) target.Anchor = evidence.Caret;
        target.Evidence = evidence;
      }
    }
    if (current != target || token.IsCancellationRequested) return null;
    if (identity.Denied || system.Foreground(identity) != ActiveWindow.Target || !system.Matches(identity, true))
      return LocationOnly(target);
    if (current != target || token.IsCancellationRequested) return null;
    Refresh(target);
    return target;
  }

  public async Task<PasteOutcome> TryPasteAsync(FocusTarget target, uint clipboardSequence, Func<bool> stillValid,
    bool image = false)
  {
    dispatcher?.VerifyAccess();
    if (posting) return PasteOutcome.Busy;
    if (disposed || current != target || target == null || stillValid == null || session == null)
      return PasteOutcome.Cancelled;

    posting = true;
    try
    {
      var outcome = await CommitAsync(target, clipboardSequence, stillValid, session.Token, image);
      await owner;
      if (current == target)
      {
        if (outcome == PasteOutcome.Sent && target.CanPaste) Refresh(target);
        else if (outcome is PasteOutcome.Blocked or PasteOutcome.TargetChanged or PasteOutcome.Unconfirmed or PasteOutcome.TimedOut ||
                 !target.CanPaste) Invalidate(target);
      }
      return outcome;
    }
    finally { target.Identity.Restoring = false; posting = false; }
  }

  private async Task<PasteOutcome> CommitAsync(FocusTarget target, uint sequence, Func<bool> valid,
    CancellationToken token, bool image)
  {
    var window = target.Identity;
    if (image && target.TextOnly) return PasteOutcome.Blocked;
    long deadline = system.Now + (target.WindowOnly ? 640 : PasteBudgetMs) + (image ? ImageBudgetMs : 0);
    PasteOutcome? Guard(bool requireTarget)
    {
      if (token.IsCancellationRequested || current != target) return PasteOutcome.Cancelled;
      if (!valid() || token.IsCancellationRequested) return PasteOutcome.Cancelled;
      if (window.Denied) return PasteOutcome.Blocked;
      if (!target.CanPaste || system.Now >= deadline) return PasteOutcome.TimedOut;
      if (sequence == 0 || sequence != system.ClipboardSequence) return PasteOutcome.ClipboardChanged;
      var front = system.Foreground(window);
      if (front == ActiveWindow.Other || (requireTarget && front != ActiveWindow.Target))
        return PasteOutcome.TargetChanged;
      return null;
    }

    if (Guard(false) is PasteOutcome first) return first;
    // Alt+数字等面板命令可能仍按住修饰键。只等待松开，不生成释放用户按键的事件。
    long keyLimit = system.Now + 180;
    while (system.ModifiersHeld)
    {
      if (system.Now >= keyLimit) return PasteOutcome.ModifiersHeld;
      await pause(10);
      await owner;
      if (Guard(false) is PasteOutcome obsolete) return obsolete;
    }

    if (!system.Matches(window, false)) return PasteOutcome.TargetChanged;
    if (Guard(false) is PasteOutcome invalid) return invalid;
    bool returning = system.Foreground(window) == ActiveWindow.Self;
    if (returning)
    {
      window.Restoring = true;
      if (!system.Activate(window)) return PasteOutcome.Blocked;
      long activationLimit = Math.Min(deadline, system.Now + 120);
      while (true)
      {
        if (Guard(false) is PasteOutcome changed) return changed;
        if (system.Now >= activationLimit) return PasteOutcome.TimedOut;
        if (system.Foreground(window) == ActiveWindow.Target)
        {
          var focus = system.ReadFocus(window);
          if (focus == RestoredFocus.Different) return PasteOutcome.TargetChanged;
          if (focus == RestoredFocus.Exact) break;
        }
        // A renderer may focus the root briefly before its child. Only wait
        // for an empty focus or that exact root, never another input control.
        await pause(8);
        await owner;
      }
      window.Restoring = false;
    }

    if (Guard(true) is PasteOutcome foreground) return foreground;
    // Even a precise UIA identity does not mean the editor has handled activation.
    // Precise Chromium targets already wait between their two UIA readings.
    bool activatingEditor = returning && window.Kind == EditorKind.Automation &&
      (target.WindowOnly || !window.Chromium);
    if (image || activatingEditor)
    {
      await pause(image ? ImageSettleMs : 60);
      await owner;
      if (Guard(true) is PasteOutcome moved) return moved;
      if (!system.Matches(window, true)) return PasteOutcome.TargetChanged;
    }
    async Task<PasteOutcome?> VerifyEditorAsync()
    {
      // A browser can acknowledge focus before its UIA provider has published a
      // move to a sibling editor or a read-only/password change. Recheck after
      // the observed update interval. Both readings must agree.
      int readings = window.Chromium && !target.WindowOnly ? 2 : 1;
      for (int i = 0; i < readings; i++)
      {
        if (i > 0)
        {
          if (system.Now + AccessibilitySettleMs >= deadline) return PasteOutcome.TimedOut;
          await pause(AccessibilitySettleMs);
          await owner;
          if (Guard(true) is PasteOutcome interrupted) return interrupted;
        }
        int budget = (int)Math.Min(target.WindowOnly ? 480 : window.Chromium && i > 0 ? 155 : 90,
          Math.Max(0, deadline - system.Now));
        var probe = target.AwaitingWindow || target.Evidence?.RoleOnly == true ? windowProbe : inspector;
        var live = await probe.InspectAsync(window, budget, token);
        await owner;
        if (Guard(true) is PasteOutcome stale) return stale;
        if (target.AwaitingWindow)
        {
          // A late first lookup never authorizes dispatch by itself. Require
          // a fresh positive result from the restored host before sending.
          if (live is not { Trusted: true, RoleOnly: true }) return PasteOutcome.TargetChanged;
          target.Evidence = live;
          target.AwaitingWindow = false;
        }
        else if (target.Evidence?.Identifies(live) != true) return PasteOutcome.TargetChanged;
      }
      return null;
    }

    // Never hold the clipboard while activating a window or sending Ctrl+V.
    // If a reader acquired it during UIA, repeat verification after waiting.
    // Nothing below this loop retries a dispatch.
    long readerLimit = system.Now + ReaderBudgetMs;
    bool confirmRelease = false;
    while (true)
    {
      bool available = system.ClipboardAvailable();
      if (available && !confirmRelease)
      {
        if (window.Kind == EditorKind.Automation)
        {
          var failure = await VerifyEditorAsync();
          await owner;
          if (failure.HasValue) return failure.Value;
        }
        if (system.ClipboardAvailable()) break;
        available = false;
      }
      // After contention, require one more free sample on a later tick. Two
      // back-to-back probes can both fall in a tiny gap between readers.
      confirmRelease = !available;
      long beforeWait = system.Now;
      long remainingWait = readerLimit - beforeWait;
      if (remainingWait <= 0) return PasteOutcome.ClipboardBusy;
      await pause((int)Math.Min(ReaderPollMs, remainingWait));
      await owner;
      // Only actual reader waits extend the deadline. A slow or stale
      // accessibility result must not borrow unused clipboard time.
      deadline += Math.Min(remainingWait, system.Now - beforeWait);
      if (Guard(true) is PasteOutcome changed) return changed;
      if (!system.Matches(window, true)) return PasteOutcome.TargetChanged;
      if (system.ModifiersHeld) return PasteOutcome.ModifiersHeld;
      if (system.Now >= readerLimit) return PasteOutcome.ClipboardBusy;
    }
    if (!system.Matches(window, true)) return PasteOutcome.TargetChanged;
    if (Guard(true) is PasteOutcome reason) return reason;
    if (system.ModifiersHeld) return PasteOutcome.ModifiersHeld;
    int remaining = (int)Math.Min(110, deadline - system.Now);
    if (remaining <= 0) return PasteOutcome.TimedOut;

    // 唯一发送点在 UI 线程。后台识别、取消回调和超时任务都没有发键能力。
    return system.Send(window, sequence, (uint)remaining);
  }

  private void Refresh(FocusTarget target)
  {
    int lifetime = target.WindowOnly ? 30000 : LifetimeMs;
    target.Refresh(system.Now + lifetime);
    expiry?.Stop();
    if (expiry != null) expiry.Interval = TimeSpan.FromMilliseconds(lifetime);
    expiry?.Start();
  }

  private void Expired(object? sender, EventArgs args)
  {
    if (current is { CanPaste: false } target) Invalidate(target);
  }

  private FocusTarget? LocationOnly(FocusTarget target)
  {
    if (current != target) return null;
    Cancel();
    return target;
  }

  private void Invalidate(FocusTarget target)
  {
    if (target != current) return;
    Cancel();
    if (dispatcher == null) TargetInvalidated?.Invoke();
    else if (!dispatcher.HasShutdownStarted)
    {
      // WinEvent 回调只撤销资格，界面通知放回消息队列，避免在系统回调栈上进入应用代码。
      dispatcher.BeginInvoke(new Action(() =>
      {
        if (!disposed && current == null) TargetInvalidated?.Invoke();
      }));
    }
  }

  public void Cancel()
  {
    dispatcher?.VerifyAccess();
    expiry?.Stop();
    current?.Revoke();
    current = null;
    watch?.Dispose();
    watch = null;
    var retiring = session;
    session = null;
    retiring?.Cancel();
    retiring?.Dispose();
  }

  public void Dispose()
  {
    dispatcher?.VerifyAccess();
    if (disposed) return;
    disposed = true;
    Cancel();
    if (expiry != null) expiry.Tick -= Expired;
    inspector.Dispose();
    if (!ReferenceEquals(windowProbe, inspector)) windowProbe.Dispose();
    TargetInvalidated = null;
  }

  // 由 Win32 回调进入时不一定有 WPF SynchronizationContext。取消钩子和最终投递必须回到创建线程。
  private readonly struct OwnerThread(Dispatcher? thread) : INotifyCompletion
  {
    public OwnerThread GetAwaiter() => this;
    public bool IsCompleted => thread == null || thread.CheckAccess();
    public void OnCompleted(Action continuation) => thread!.BeginInvoke(DispatcherPriority.Input, continuation);
    public void GetResult() => thread?.VerifyAccess();
  }
}
