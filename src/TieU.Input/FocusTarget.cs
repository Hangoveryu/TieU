using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace TieU.Input;

public enum PasteOutcome
{
  Cancelled,
  Sent,
  Busy,
  TargetChanged,
  ClipboardChanged,
  ClipboardBusy,
  ModifiersHeld,
  TimedOut,
  Blocked,
  Unconfirmed
}

public sealed class FocusTarget
{
  private readonly Func<long> now;
  private long validUntil;
  private int revoked;

  internal FocusTarget(WindowIdentity identity, Func<long> now)
  {
    Identity = identity;
    this.now = now;
    Anchor = identity.Anchor;
  }

  public bool CanPaste => Volatile.Read(ref revoked) == 0 && now() < Interlocked.Read(ref validUntil);
  public string ProcessName => Identity.Name;
  public IntPtr Window => Identity.Root;
  public Rectangle? Anchor { get; internal set; }
  public bool IsCaret => Identity.IsCaret || Evidence?.Caret.HasValue == true;
  public bool TextOnly => Identity.TextOnly;
  public bool WindowOnly => AwaitingWindow || Evidence?.WindowOnly == true;
  internal bool AwaitingWindow { get; set; }

  internal WindowIdentity Identity { get; }
  internal EditorEvidence? Evidence { get; set; }
  internal bool Revoked => Volatile.Read(ref revoked) != 0;
  internal void Revoke() => Interlocked.Exchange(ref revoked, 1);
  internal void Refresh(long expiry) => Interlocked.Exchange(ref validUntil, expiry);
}

internal enum EditorKind { None, NativeEdit, Automation }
internal enum ActiveWindow { Other, Self, Target }
internal enum RestoredFocus { Pending, Exact, Different }

internal sealed class WindowIdentity(
  IntPtr root, IntPtr focus, uint processId, uint threadId, long birth, string name,
  EditorKind kind, Rectangle? anchor, bool isCaret, bool textOnly = false, bool chromium = false,
  bool embedded = false, bool allowWindow = false)
{
  internal IntPtr Root { get; } = root;
  internal IntPtr Focus { get; } = focus;
  internal uint ProcessId { get; } = processId;
  internal uint ThreadId { get; } = threadId;
  internal long Birth { get; } = birth;
  internal string Name { get; } = name;
  internal EditorKind Kind { get; } = kind;
  internal Rectangle? Anchor { get; } = anchor;
  internal bool IsCaret { get; } = isCaret;
  internal bool TextOnly { get; } = textOnly;
  internal bool Chromium { get; } = chromium;
  internal bool Embedded { get; } = embedded;
  internal bool AllowWindow { get; } = allowWindow;
  // A slow provider may finish after the panel opened. Its only remaining
  // authority is to veto the same capture, never to enable a paste.
  private volatile bool denied;
  internal bool Denied => denied;
  internal void Deny() => denied = true;
  internal bool Restoring { get; set; }
  internal bool IsTransientRoot(IntPtr focus) =>
    Restoring && Embedded && AllowWindow && Root != Focus && focus == Root;

  internal WindowIdentity WithCompatibility() => new(Root, Focus, ProcessId, ThreadId, Birth, Name, Kind,
    Anchor, IsCaret, TextOnly, Chromium, Embedded, true);
}

internal sealed class EditorEvidence(int[] runtimeId, int controlType, Rectangle? bounds, bool editable,
  Rectangle? caret = null, bool windowOnly = false)
{
  internal static readonly EditorEvidence ProviderBusy = new(Array.Empty<int>(), 0, null, false);
  internal static readonly EditorEvidence Rejected = new(Array.Empty<int>(), 0, null, false);
  private readonly int[] id = runtimeId;
  private readonly int type = controlType;
  internal Rectangle? Bounds { get; } = bounds;
  internal Rectangle? Caret { get; } = caret;
  internal bool Trusted { get; } = editable && runtimeId.Length > 0;
  internal bool WindowOnly { get; } = windowOnly;
  internal bool RoleOnly => WindowOnly && type == -1;

  internal bool Identifies(EditorEvidence? live) =>
    Trusted && live is { Trusted: true } && WindowOnly == live.WindowOnly &&
    type == live.type && id.SequenceEqual(live.id);
}

internal interface IFocusSystem
{
  long Now { get; }
  uint ClipboardSequence { get; }
  bool ClipboardAvailable();
  bool ModifiersHeld { get; }
  WindowIdentity? Capture();
  IDisposable? Watch(WindowIdentity window, Action revoke);
  ActiveWindow Foreground(WindowIdentity window);
  RestoredFocus ReadFocus(WindowIdentity window);
  bool Matches(WindowIdentity window, bool requireFocus);
  bool Activate(WindowIdentity window);
  PasteOutcome Send(WindowIdentity window, uint sequence, uint timeoutMs);
}

internal interface IEditorInspector : IDisposable
{
  void WarmUp();
  Task<EditorEvidence?> InspectAsync(WindowIdentity target, int budgetMs, CancellationToken cancellation);
}
