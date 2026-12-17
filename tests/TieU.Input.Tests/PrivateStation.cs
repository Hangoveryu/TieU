using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace TieU.Input.Tests;

internal static partial class Program
{
  private static string ObjectName(IntPtr handle)
  {
    var value = new StringBuilder(256);
    if (!GetUserObjectInformation(handle, 2, value, value.Capacity * 2, out _))
      throw new InvalidOperationException("unknown private object");
    return value.ToString();
  }

  private static string VerifyStation()
  {
    string station = ObjectName(GetProcessWindowStation());
    if (!Regex.IsMatch(station, "^TieULab-[a-f0-9]{32}$") ||
        ObjectName(GetThreadDesktop(GetCurrentThreadId())) != "Synthetic" ||
        Environment.GetEnvironmentVariable("TIEU_DESKTOP") != station + @"\Synthetic")
      throw new InvalidOperationException("private station required");
    return station;
  }

  private static int PrivateStation()
  {
    string station = VerifyStation();
    string path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, station + ".report");
    using var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write), Encoding.UTF8) { AutoFlush = true };
    Console.SetOut(output);
    int exit = 1;
    var dispatcher = Dispatcher.CurrentDispatcher;
    dispatcher.BeginInvoke(new Action(async () =>
    {
      try
      {
        await TestWindowMessages();
        await DispatcherOwnership();
        await TestFixture();
        Console.WriteLine($"PASS private tests={passed}");
        exit = 0;
      }
      catch (Exception ex) { Console.WriteLine($"FAIL {ex.GetType().Name} {ex.Message}"); }
      finally { dispatcher.BeginInvokeShutdown(DispatcherPriority.Send); }
    }));
    Dispatcher.Run();
    return exit;
  }

  private static async Task TestWindowMessages()
  {
    VerifyStation();
    using (var actual = new GlobalHotKey())
    {
      // 私有站的系统注册会被拒绝。验证此情形不会误报已启用。
      bool result = actual.TryRegister("Ctrl+Alt+Shift+F23", out string message);
      if (result) Check(actual.Current == "Ctrl+Alt+Shift+F23", "station supported registration");
      else
      {
        Check(actual.Current == null && message.Length != 0, "station refusal leaves hotkey disabled");
        Console.WriteLine("UNAVAILABLE interactive registration, conflict and release");
      }
    }

    int id = 0, fired = 0;
    uint expected = 0;
    var fake = new HotKeyBinding((candidate, chord) => { id = candidate; expected = chord; return 0; }, _ => true);
    using var window = new GlobalHotKey(fake);
    window.Pressed += () => fired++;
    Check(window.TryRegister("Ctrl+Shift+Z", out _), "simulated registration");
    Check(PostMessage(window.Handle, 0x312, new IntPtr(id), new IntPtr(expected)), "post to own private HWND_MESSAGE");
    var timer = Stopwatch.StartNew();
    while (fired == 0 && timer.ElapsedMilliseconds < 500) await Task.Delay(10);
    Check(fired == 1, "valid WM_HOTKEY reached Pressed");
    int staleId = id;
    uint staleChord = expected;
    Check(window.TryRegister("Ctrl+Alt+K", out _), "simulated shortcut replacement");
    PostMessage(window.Handle, 0x312, new IntPtr(staleId), new IntPtr(staleChord));
    PostMessage(window.Handle, 0x312, new IntPtr(id), new IntPtr(staleChord));
    await Task.Delay(40);
    Check(fired == 1, "stale and mismatched WM_HOTKEY ignored");
    window.Dispose();
    Check(window.Current == null && !window.TryRegister("F8", out _), "disposed message window refuses new bindings");
    await WinVSwitch();
  }

  private static async Task WinVSwitch()
  {
    bool canInstall = false, released = false, ordinary = false, releaseOkay = true;
    int calls = 0;
    Action? invoke = null;
    var keys = new HotKeyBinding((_, _) => { ordinary = true; return 0; },
      _ => { if (releaseOkay) ordinary = false; return releaseOkay; });
    using var owner = new GlobalHotKey(keys, signal =>
    {
      if (!canInstall) return null;
      invoke = signal;
      released = false;
      return new ReleaseProbe(() => released = true);
    });
    owner.Pressed += () => ++calls;
    Check(owner.TryRegister("Alt+C", out _), "new default accepted");
    Check(!owner.EnableWinV(out _) && ordinary && owner.Current == "Alt+C", "rejected takeover preserves default");
    canInstall = true;
    releaseOkay = false;
    Check(!owner.EnableWinV(out _) && released && ordinary, "unregister failure unhooks candidate");
    releaseOkay = true;
    Check(owner.EnableWinV(out _) && !ordinary && owner.Current == "Win+V", "exclusive Win+V takeover");
    Check(!owner.TryRegister("F8", out _), "ordinary shortcut suspended");
    invoke!();
    await Task.Delay(60);
    Check(calls == 1, "post activation to UI");
    invoke!();
    owner.DisableWinV();
    Check(released && owner.TryRegister("Alt+C", out _) && ordinary, "restore default after disabling");
    await Task.Delay(60);
    Check(calls == 1, "ignore stale activation");
    Check(owner.EnableWinV(out _), "can activate twice");
    owner.Dispose();
    Check(released && !ordinary && !owner.WinVActive && owner.Current == null, "exit releases all shortcuts");
  }

  private sealed class ReleaseProbe(Action release) : IDisposable
  {
    public void Dispose() => release();
  }

  private static async Task DispatcherOwnership()
  {
    var dispatcher = Dispatcher.CurrentDispatcher;
    var fake = new Fake { Identity = Window(EditorKind.Automation) };
    bool same = true;
    fake.BeforeMatch = () => same &= dispatcher.CheckAccess();
    using var coordinator = new FocusCoordinator(fake, fake, Task.Delay, dispatcher);
    var context = SynchronizationContext.Current;
    var gate = new TaskCompletionSource<EditorEvidence?>(TaskCreationOptions.RunContinuationsAsynchronously);
    fake.Inspection = () => gate.Task;
    Task<FocusTarget?> capture;
    try
    {
      SynchronizationContext.SetSynchronizationContext(null);
      capture = coordinator.CaptureAsync();
    }
    finally { SynchronizationContext.SetSynchronizationContext(context); }
    gate.SetResult(Evidence());
    var candidate = (await capture)!;
    Check(same && candidate.CanPaste, "capture without synchronization context returns to UI thread");
    gate = new TaskCompletionSource<EditorEvidence?>(TaskCreationOptions.RunContinuationsAsynchronously);
    Task<PasteOutcome> posting;
    try
    {
      SynchronizationContext.SetSynchronizationContext(null);
      posting = coordinator.TryPasteAsync(candidate, 24, dispatcher.CheckAccess);
    }
    finally { SynchronizationContext.SetSynchronizationContext(context); }
    gate.SetResult(Evidence());
    Check(await posting == PasteOutcome.Sent && same && fake.Sent == 1, "final synthetic dispatch on UI thread");
  }

  private static void Report(string label, double[] samples)
  {
    Array.Sort(samples);
    int count = samples.Length;
    double p50 = (samples[(count - 1) / 2] + samples[count / 2]) / 2;
    double p95 = samples[(int)Math.Ceiling(count * .95) - 1];
    Console.WriteLine(FormattableString.Invariant($"ms {label} n={count} p50={p50:F4} p95={p95:F4} max={samples[count-1]:F4}"));
  }

  private static async Task TestFixture()
  {
    VerifyStation();
    IntPtr root = new(long.Parse(Environment.GetEnvironmentVariable("TIEU_TEST_ROOT")!));
    IntPtr editor = new(long.Parse(Environment.GetEnvironmentVariable("TIEU_TEST_EDIT")!));
    uint pid = uint.Parse(Environment.GetEnvironmentVariable("TIEU_TEST_OWNER")!);
    bool Owned(IntPtr hwnd) => hwnd != IntPtr.Zero &&
      Native.GetWindowThreadProcessId(hwnd, out uint owner) != 0 && owner == pid &&
      Native.GetAncestor(hwnd, Native.ParentRoot) == root;
    if (pid == 0 || !Owned(root) || !Owned(editor)) throw new InvalidOperationException("unexpected fixture");
    var system = new WindowsFocusSystem();
    var captured = system.Inspect(root);
    if (captured == null) throw new InvalidOperationException("fixture capture failed");
    if (!Native.IsWindowVisible(root) || !Native.IsWindowVisible(editor))
    {
      Check(captured.Kind == EditorKind.None, "production rules reject hidden station ancestor");
      Console.WriteLine("SIMULATED visibility of private desktop, own WS_VISIBLE only");
      system = new WindowsFocusSystem(h => Owned(h) && (Native.GetWindowLongPtr(h, -16).ToInt64() & 0x10000000) != 0);
      captured = system.Inspect(root) ?? throw new InvalidOperationException("no fixture identity");
    }
    Check(captured.Kind == EditorKind.NativeEdit && captured.ProcessId == pid && captured.Birth > 0 &&
      captured.Focus == editor && captured.Name.Length > 0 && !captured.Name.Contains("\\"),
      "native Edit and process identity");
    Check(new FocusTarget(captured, () => 0).TextOnly, "plain EDIT has no image target");
    Check(captured.IsCaret && captured.Anchor != null && Native.GetWindowRect(editor, out var bounds) &&
      bounds.Bounds.Contains(captured.Anchor.Value), "fixture caret inside physical edit bounds");
    var panel = PanelPlacement.GetBounds(PanelPlacement.CapturePointer(), 404, 536, root);
    Check(panel.Width > 0 && panel.Height > 0, "physical monitor placement");
    Check(system.Matches(captured, true), "same GUI thread and editor");
    var recycled = new WindowIdentity(root, editor, pid, captured.ThreadId, captured.Birth + 1,
      captured.Name, captured.Kind, captured.Anchor, captured.IsCaret);
    Check(!system.Matches(recycled, true), "mismatched real process creation time rejected");
    Check(system.Foreground(captured) != ActiveWindow.Target, "noninteractive foreground cannot authorize automatic paste");
    Console.WriteLine("UNAVAILABLE interactive focus restoration");

    void Host(uint action)
    {
      VerifyStation();
      if (!Owned(root) || Native.SendMessageTimeout(root, 0x8000 + action, IntPtr.Zero, IntPtr.Zero, Native.SendFlags,
          500, out var result) == IntPtr.Zero || result.ToUInt64() != 1) throw new Exception($"fixture action failed {action}");
    }

    // 独立校验标准 Edit 的传输，仅允许向同站合成夹具发送 WM_PASTE。没有键鼠事件。
    var inspectTimes = new double[30];
    var postTimes = new double[30];
    for (int i = 0; i < 30; i++)
    {
      VerifyStation();
      var timer = Stopwatch.StartNew();
      var recaptured = system.Inspect(root);
      inspectTimes[i] = timer.Elapsed.TotalMilliseconds;
      if (recaptured?.Kind != EditorKind.NativeEdit || recaptured.Focus != captured.Focus)
        throw new InvalidOperationException($"fixture capture failed {i}");
      if (!Owned(editor) || !system.Matches(captured, true))
        throw new InvalidOperationException($"fixture identity lost {i}");
      timer.Restart();
      if (WindowsFocusSystem.DirectPaste(editor, 180) != PasteOutcome.Sent)
        throw new InvalidOperationException($"fixture transport failed {i}");
      postTimes[i] = timer.Elapsed.TotalMilliseconds;
      Host(1);
    }
    Report("inspect", inspectTimes);
    Report("direct", postTimes);
    Check(true, "30 explicit WM_PASTE calls with independent exact content checks");
    Host(2);
    Check(!system.Matches(captured, false), "same-window sibling edit blocks stale target");
    Host(3);
    Check(system.Inspect(root)?.Kind == EditorKind.None && !system.Matches(captured, true), "dynamic password mask blocks edit");
    Host(4);
    Check(system.Inspect(root)?.Kind == EditorKind.None && !system.Matches(captured, true), "read-only edit rejected");
    Host(5);
    Check(system.Matches(captured, true), "restored ordinary editor");
    bool invalidated = false;
    using var watch = system.Watch(captured, () => invalidated = true);
    Host(6);
    Check(!system.Matches(captured, false), "destroyed HWND refused");
    if (watch == null) Console.WriteLine("UNAVAILABLE native WinEvent subscription on this station");
    else
    {
      var timer = Stopwatch.StartNew();
      while (!invalidated && timer.ElapsedMilliseconds < 500) await Task.Delay(10);
      Check(invalidated, "WinEvent destroys session when original editor closes");
    }
  }

  [DllImport("user32.dll")] private static extern IntPtr GetProcessWindowStation();
  [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
  [DllImport("user32.dll")] private static extern IntPtr GetThreadDesktop(uint thread);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder value, int size, out int needed);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);
}
