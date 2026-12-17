using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Threading;
using TieU.Input;

namespace TieU.Input.Tests;

// Read-only. The parent passes the new test browser or blank Word PID.
// Never reads or writes a clipboard and never sends input.
internal static partial class Program
{
  private static int EditorProbe()
  {
    if (!Console.IsInputRedirected || !Console.IsOutputRedirected ||
        !Guid.TryParseExact(Environment.GetEnvironmentVariable("TIEU_DEMO_ID"), "N", out Guid token) ||
        Console.ReadLine() != token.ToString("N") || !uint.TryParse(Console.ReadLine(), out uint pid) ||
        pid == 0) return 2;
    using var process = Process.GetProcessById((int)pid);
    bool word = process.ProcessName.Equals("WINWORD", StringComparison.OrdinalIgnoreCase);
    if (!word && process.ProcessName is not ("chrome" or "msedge")) return 3;
    int result = 1;
    var dispatcher = Dispatcher.CurrentDispatcher;
    dispatcher.BeginInvoke(new Action(async () =>
    {
      try
      {
        var safety = new ProbeFocusSystem(pid);
        using var coordinator = new FocusCoordinator(safety, new EditorInspector(), Task.Delay, dispatcher);
        using var inspector = new EditorInspector();
        coordinator.WarmUp();
        inspector.WarmUp();
        var active = IntPtr.Zero;
        bool Ours()
        {
          if (process.HasExited) return false;
          var current = Native.GetForegroundWindow();
          if (current == IntPtr.Zero || Native.GetWindowThreadProcessId(current, out uint owner) == 0 || owner != pid)
            return false;
          if (active == IntPtr.Zero) active = current;
          return current == active;
        }

        Console.WriteLine("ready");
        FocusTarget? saved = null;
        for (int i = 0; i < 128; i++)
        {
          var request = await Task.Run(Console.ReadLine);
          if (request == "done") { result = 0; return; }
          if (request is not ("capture" or "compare" or "traits" or "check")) return;
          if (active == IntPtr.Zero)
            for (int retry = 0; retry < 25 && !Ours(); retry++) await Task.Delay(40);
          if (!Ours()) { Console.WriteLine("lost"); return; }
          var timer = Stopwatch.StartNew();
          if (request == "traits")
          {
            string traits = await Task.Run(() => EditorTraits(pid));
            if (!Ours()) return;
            Console.WriteLine("traits " + traits);
          }
          else if (request == "capture")
          {
            saved = await coordinator.CaptureAsync();
            if (!Ours() || saved?.Window != active || saved.Identity.ProcessId != pid)
            { Console.WriteLine("lost"); return; }
            var rect = saved.Anchor.GetValueOrDefault();
            Console.WriteLine(FormattableString.Invariant(
              $"capture {timer.Elapsed.TotalMilliseconds:F2} {saved.CanPaste} {saved.IsCaret} {rect.Width} {rect.Height} {saved.Identity.Kind} {saved.TextOnly}"));
          }
          else if (request == "check")
          {
            if (saved == null || (!word && !saved.Identity.Chromium)) return;
            var outcome = await coordinator.TryPasteAsync(saved, 1, Ours);
            if (!Ours()) { Console.WriteLine("lost"); return; }
            Console.WriteLine(FormattableString.Invariant(
              $"check {timer.Elapsed.TotalMilliseconds:F2} {outcome == PasteOutcome.Sent} {outcome}"));
          }
          else
          {
            if (saved == null) return;
            var evidence = await inspector.InspectAsync(saved.Identity, 90, CancellationToken.None);
            if (!Ours()) { Console.WriteLine("lost"); return; }
            bool same = saved.CanPaste && saved.Evidence?.Identifies(evidence) == true;
            Console.WriteLine(FormattableString.Invariant(
              $"compare {timer.Elapsed.TotalMilliseconds:F2} {same} {evidence?.Trusted == true}"));
          }
        }
      }
      catch (Exception ex) { Console.Error.WriteLine(ex.GetType().Name); }
      finally { dispatcher.InvokeShutdown(); }
    }));
    Dispatcher.Run();
    return result;
  }

  // The real coordinator runs all checks. The boundary cannot activate, inspect
  // a clipboard, send a key or dispatch a paste message, even on test failure.
  private sealed class ProbeFocusSystem(uint pid) : IFocusSystem
  {
    private readonly WindowsFocusSystem native = new();
    public long Now => native.Now;
    public uint ClipboardSequence => 1;
    public bool ModifiersHeld => false;
    public WindowIdentity? Capture()
    {
      var window = native.Capture();
      return window?.ProcessId == pid ? window : null;
    }
    public IDisposable? Watch(WindowIdentity window, Action revoke) => native.Watch(window, revoke);
    public ActiveWindow Foreground(WindowIdentity window) => native.Foreground(window);
    public RestoredFocus ReadFocus(WindowIdentity window) => native.ReadFocus(window);
    public bool Matches(WindowIdentity window, bool requireFocus) => native.Matches(window, requireFocus);
    public bool Activate(WindowIdentity window) => false;
    public PasteOutcome Send(WindowIdentity window, uint sequence, uint timeoutMs) => PasteOutcome.Sent;
  }

  private static string EditorTraits(uint pid)
  {
    // Only return control properties and flags. No labels, IDs, URLs or values.
    var focused = AutomationElement.FocusedElement;
    if (focused == null || focused.Current.ProcessId != pid || focused.Current.IsPassword) return "skip";
    string Flag(object flag) => flag is bool b ? (b ? "true" : "false") : "unknown";
    var readOnly = focused.GetCurrentPropertyValue(ValuePattern.IsReadOnlyProperty, true);
    string patternReadOnly = "unknown";
    int boxes = -1;
    string size = "-";
    if (focused.TryGetCurrentPattern(TextPattern.Pattern, out var available) && available is TextPattern text)
    {
      patternReadOnly = Flag(text.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute));
      var spans = text.GetSelection();
      if (spans.Length == 1)
      {
        var areas = spans[0].GetBoundingRectangles();
        boxes = areas.Length;
        if (boxes == 1) size = $"{areas[0].Width}x{areas[0].Height}";
      }
    }
    return $"type={focused.Current.ControlType.Id} focused={focused.Current.HasKeyboardFocus} readonly={Flag(readOnly)} pattern={patternReadOnly} boxes={boxes} size={size}";
  }
}
