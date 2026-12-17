using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Match = TieU.Input.WindowEditor.Match;

namespace TieU.Input.Tests;

internal static partial class Program
{
  private sealed class FocusNode(AccessibleRole role, AccessibleStates state) : AccessibleObject
  {
    internal FocusNode? Next;
    public override AccessibleObject GetFocused() => Next ?? this;
    public override AccessibleRole Role => role;
    public override AccessibleStates State => state;
    public override string Name => throw new InvalidOperationException("read a control name");
    public override string Value => throw new InvalidOperationException("read a control value");
  }

  private static async Task WindowPasteRules()
  {
    var outer = new FocusNode(AccessibleRole.Pane, AccessibleStates.None);
    var doc = new FocusNode(AccessibleRole.Document, AccessibleStates.ReadOnly);
    outer.Next = doc;
    doc.Next = new FocusNode(AccessibleRole.Text, AccessibleStates.Focused);
    Check(WindowEditor.FocusedRole(outer) == Match.Text, "MSAA focus follows pane and read-only document to text");
    doc.Next = new FocusNode(AccessibleRole.Text, AccessibleStates.Focused | AccessibleStates.Protected);
    Check(WindowEditor.FocusedRole(outer) == Match.Rejected, "protected inner field is not a document shell");
    doc.Next = outer;
    Check(WindowEditor.FocusedRole(outer) == Match.Missing, "cycle in accessible focus chain is bounded");
    const int focused = 0x100004;
    Check(WindowEditor.Classify(42, focused) == Match.Text, "focused accessible text");
    Check(WindowEditor.Classify(42, 0x100000) == Match.Missing, "focusable is not focused");
    foreach (int flag in new[] { 1, 0x40, 0x8000, 0x10000, 0x20000000 })
      Check(WindowEditor.Classify(42, focused | flag) == Match.Rejected, $"blocked state {flag}");
    Check(WindowEditor.Classify(43, focused) == Match.Rejected, "button never treated as editor");
    Check(WindowEditor.Classify(16, focused) == Match.Container, "custom pane is a container");
    static EditorEvidence Host(Match role, int id = 21) =>
      WindowEditor.ForHost(50030, new[] { id }, role, true, false, true, null);
    var text = Host(Match.Text);
    Check(text.Trusted && text.WindowOnly && text.Identifies(Host(Match.Text)),
      "writable child inside unfocused read-only outer document");
    foreach (var role in new[] { Match.Rejected, Match.Missing, Match.Container })
      Check(!Host(role).Trusted && !WindowEditor.ForWindow(role).Trusted, $"no text evidence {role}");
    Check(!text.Identifies(Host(Match.Text, 22)) && !text.Identifies(WindowEditor.ForWindow(Match.Text)),
      "host identity cannot change or downgrade");
    Check(WindowEditor.ForHost(50033, new[] { 14 }, Match.Container, false, true, false, null).Trusted &&
      !WindowEditor.ForHost(50033, new[] { 14 }, Match.Container, false, true, true, null).Trusted &&
      !WindowEditor.ForHost(50033, new[] { 14 }, Match.Rejected, false, true, false, null).Trusted,
      "custom client requires safe state and honors explicit rejections");

    static WindowIdentity Renderer(bool embedded) => new(new IntPtr(6), new IntPtr(42), 22, 11, 123,
      "TestHost", EditorKind.Automation, null, false, chromium: true, embedded: embedded);
    static Task<EditorEvidence?> Result(EditorEvidence? value) => Task.FromResult(value);
    var system = new Fake { Identity = Renderer(true), Inspection = () => Result(text) };
    using var focus = system.Coordinator();
    Check((await focus.CaptureAsync(false))?.CanPaste == false, "compatibility disabled");
    var item = (await focus.CaptureAsync(true))!;
    Check(item.CanPaste && item.WindowOnly && !item.Identity.IsTransientRoot(item.Window),
      "window mode has an explicit destination");
    system.Front = ActiveWindow.Self;
    system.Restored = RestoredFocus.Pending;
    system.OnPause = delay =>
    {
      if (delay == 8)
      {
        Check(item.Identity.IsTransientRoot(item.Window) && !item.Identity.IsTransientRoot(new IntPtr(7)),
          "only the original root is transient during activation");
        system.Restored = RestoredFocus.Exact;
      }
      else Check(delay == 60 && !item.Identity.Restoring, "settle after focus returned");
      return Task.CompletedTask;
    };
    Check(await focus.TryPasteAsync(item, 24, () => true) == PasteOutcome.Sent && system.Sent == 1,
      "same window restored, dispatched once");
    system.Now += 29999;
    Check(item.CanPaste && await focus.TryPasteAsync(item, 24, () => true) == PasteOutcome.Sent &&
      system.Activations == 1 && system.Sent == 2, "pinned window renews without extra activation");
    system.Now += 30000;
    Check(!item.CanPaste && await focus.TryPasteAsync(item, 24, () => true) == PasteOutcome.TimedOut,
      "window-only authorization expires");
    item = (await focus.CaptureAsync(true))!;
    system.Front = ActiveWindow.Self;
    system.OnPause = _ => { system.ClipboardSequence++; return Task.CompletedTask; };
    Check(await focus.TryPasteAsync(item, 24, () => true) == PasteOutcome.ClipboardChanged &&
      !item.Identity.Restoring && system.Sent == 2, "clipboard changed while renderer settled");
    system.OnPause = null;
    system.Inspection = () => Result(Evidence());
    item = (await focus.CaptureAsync(true))!;
    system.Inspection = () => Result(text);
    Check(!item.WindowOnly && await focus.TryPasteAsync(item, 25, () => true) == PasteOutcome.TargetChanged &&
      system.Sent == 2, "precise element cannot become a window on restore");
    system.Inspection = () => Result(Evidence(editable: false));
    Check((await focus.CaptureAsync(true))?.CanPaste == false, "compatibility cannot override an explicit denial");

    var busy = EditorEvidence.ProviderBusy;
    system.Inspection = () => Result(busy);
    system.Identity = Renderer(false);
    Check((await focus.CaptureAsync(true))?.CanPaste == false, "browser cannot fall back after a timeout");
    system.Identity = Renderer(true);
    foreach (var attempt in new[] { busy, null, Evidence(editable: false), WindowEditor.ForWindow(Match.Container) })
    {
      system.Inspection = () => Result(busy);
      var candidate = (await focus.CaptureAsync(true))!;
      system.Inspection = () => Result(attempt);
      Check(candidate.AwaitingWindow && await focus.TryPasteAsync(candidate, 25, () => true) ==
        PasteOutcome.TargetChanged && system.Sent == 2, "slow provider needs a fresh positive text role");
    }
    system.Inspection = () => Result(busy);
    var denied = (await focus.CaptureAsync(true))!;
    denied.Identity.Deny();
    system.Inspection = () => Result(WindowEditor.ForWindow(Match.Text));
    Check(await focus.TryPasteAsync(denied, 25, () => true) == PasteOutcome.Blocked && system.Sent == 2,
      "a late explicit password denial beats a later text role");
    system.Inspection = () => Result(busy);
    var slow = (await focus.CaptureAsync(true))!;
    system.Inspection = () => Result(WindowEditor.ForWindow(Match.Text));
    Check(slow.WindowOnly && await focus.TryPasteAsync(slow, 25, () => true) == PasteOutcome.Sent &&
      !slow.AwaitingWindow && slow.WindowOnly && system.Sent == 3, "resolved candidate retains window label");
    system.Inspection = () => Result(WindowEditor.ForWindow(Match.Rejected));
    Check(await focus.TryPasteAsync(slow, 25, () => true) == PasteOutcome.TargetChanged &&
      system.Sent == 3, "later protected role prevents pinned paste");

    using var gate = new ManualResetEventSlim();
    var late = Renderer(true).WithCompatibility();
    using var stalled = new EditorInspector(_ => { gate.Wait(1000); return EditorEvidence.Rejected; });
    try
    {
      var result = await stalled.InspectAsync(late, 25, CancellationToken.None);
      Check(result == busy && !result.Trusted, "provider timeout never grants permission");
    }
    finally { gate.Set(); }
    Check(SpinWait.SpinUntil(() => late.Denied, 1000) && !slow.Identity.Denied,
      "late rejection only affects its own capture");
  }
}
