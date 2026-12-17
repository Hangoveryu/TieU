using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Threading;
using TieU.Input;

namespace TieU.Input.Tests;

// Read-only. The parent passes the PID of an explicitly selected editor host.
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
    bool client = process.ProcessName.ToLowerInvariant() is "steamwebhelper" or "steam" or "youku";
    if (!word && !client && process.ProcessName is not ("chrome" or "msedge")) return 3;
    int result = 1;
    var dispatcher = Dispatcher.CurrentDispatcher;
    dispatcher.BeginInvoke(new Action(async () =>
    {
      try
      {
        var safety = new ProbeFocusSystem(pid);
        using var coordinator = new FocusCoordinator(safety, new EditorInspector(), Task.Delay, dispatcher,
          EditorInspector.WindowProbe());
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
          if (request == "dwell") { await Task.Delay(450); continue; }
          if (request is not ("capture" or "compare" or "traits" or "check" or "role" or "handoff")) return;
          if (active == IntPtr.Zero)
            for (int retry = 0; retry < 25 && !Ours(); retry++) await Task.Delay(40);
          if (!Ours()) { Console.WriteLine("lost"); return; }
          var timer = Stopwatch.StartNew();
          if (request == "role")
          {
            var identity = safety.Capture();
            if (identity == null || identity.Kind != EditorKind.Automation) return;
            var match = await Task.Run(() => WindowEditor.FocusedRole(identity.Focus));
            if (!Ours()) return;
            var raw = await inspector.InspectAsync(identity.WithCompatibility(), 1200, CancellationToken.None);
            Console.WriteLine($"role {timer.Elapsed.TotalMilliseconds:F2} {identity.Chromium} {match} result={raw?.Trusted} host={raw?.WindowOnly}");
          }
          else if (request == "traits")
          {
            string traits = await Task.Run(() => EditorTraits(pid));
            if (!Ours()) return;
            Console.WriteLine("traits " + traits);
          }
          else if (request == "capture")
          {
            saved = await coordinator.CaptureAsync(allowWindowPaste: true);
            if (!Ours() || saved?.Window != active || saved.Identity.ProcessId != pid)
            { Console.WriteLine("lost"); return; }
            var rect = saved.Anchor.GetValueOrDefault();
            Console.WriteLine(FormattableString.Invariant(
              $"capture {timer.Elapsed.TotalMilliseconds:F2} {saved.CanPaste} {saved.IsCaret} {rect.Width} {rect.Height} {saved.Identity.Kind} {saved.TextOnly} {saved.WindowOnly}"));
          }
          else if (request == "handoff" && client)
          {
            if (saved?.CanPaste != true || !Ours()) { Console.WriteLine("handoff unavailable"); continue; }
            var panel = new System.Windows.Window
            {
              Title = "TieU · 仅验证窗口焦点", Width = 310, Height = 100, ShowInTaskbar = false,
              Content = new System.Windows.Controls.TextBlock { Text = "焦点验证，不读取剪贴板，不粘贴" }
            };
            try
            {
              panel.Show();
              safety.Panel = new System.Windows.Interop.WindowInteropHelper(panel).Handle;
              await Task.Delay(350);
              if (!panel.IsActive || Native.GetForegroundWindow() != safety.Panel)
              { Console.WriteLine("handoff inactive"); return; }
              var outcome = await coordinator.TryPasteAsync(saved, 1, () => !process.HasExited &&
                (Ours() || Native.GetForegroundWindow() == safety.Panel));
              Console.WriteLine($"handoff {outcome} original={Ours()}");
            }
            finally { safety.Panel = IntPtr.Zero; panel.Close(); }
          }
          else if (request == "check")
          {
            if (saved == null || (!word && !client && !saved.Identity.Chromium)) return;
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

  // Only handoff can restore a known host from our own active panel. Clipboard
  // and dispatch are stubs even during that test and on all failure paths.
  private sealed class ProbeFocusSystem(uint pid) : IFocusSystem
  {
    private readonly WindowsFocusSystem native = new();
    public long Now => native.Now;
    public uint ClipboardSequence => 1;
    public bool ClipboardAvailable() => throw new InvalidOperationException("focus-only probe");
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
    public IntPtr Panel { get; set; }
    public bool Activate(WindowIdentity window) => Panel != IntPtr.Zero && Native.GetForegroundWindow() == Panel &&
      window.ProcessId == pid && native.Activate(window);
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
