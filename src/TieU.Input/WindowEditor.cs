using System;
using System.Runtime.InteropServices;
using Accessibility;

namespace TieU.Input;

// Some renderers expose only the outer document through UI Automation.
// Follow the keyboard focus, never the mouse, without fetching any strings.
internal static class WindowEditor
{
  internal enum Match { Missing, Rejected, Container, Text }
  private const int ClientRole = 10, PaneRole = 16, TextRole = 42, WindowRole = 9;
  private const int Focused = 4, Unavailable = 1, ReadOnly = 0x40, Invisible = 0x8000,
    Offscreen = 0x10000, Protected = 0x20000000;

  internal static Match Classify(int role, int state)
  {
    if ((state & (Unavailable | ReadOnly | Invisible | Offscreen | Protected)) != 0)
      return Match.Rejected;
    if ((state & Focused) == 0) return Match.Missing;
    return role switch
    {
      TextRole => Match.Text,
      ClientRole or PaneRole or WindowRole => Match.Container,
      _ => Match.Rejected
    };
  }

  internal static Match FocusedRole(IntPtr hwnd)
  {
    const uint client = 0xfffffffc;
    var iid = typeof(IAccessible).GUID;
    if (AccessibleObjectFromWindow(hwnd, client, ref iid, out var item) != 0 || item == null)
      return Match.Missing;
    return FocusedRole(item);
  }

  internal static Match FocusedRole(IAccessible item)
  {
    // Read state only on the actual leaf. A document can legitimately be
    // read-only even while its focused search field is editable.
    for (int depth = 0; depth < 8; depth++)
    {
      object next = item.accFocus;
      if (next is IAccessible inner && !ReferenceEquals(inner, item))
      {
        item = inner;
        continue;
      }
      int id = next is int index ? index : 0;
      if (id < 0 || item.get_accState(id) is not int flags || item.get_accRole(id) is not int role)
        return Match.Missing;
      return Classify(role, flags);
    }
    return Match.Missing;
  }

  internal static EditorEvidence ForWindow(Match match) =>
    new(new[] { (int)match }, -1, null, match == Match.Text, windowOnly: true);

  internal static EditorEvidence ForHost(int type, int[]? host, Match match, bool documentShell,
    bool focusedAndSafe, bool readOnly, System.Drawing.Rectangle? anchor)
  {
    bool permit = match != Match.Rejected && (documentShell ? match == Match.Text :
      !readOnly && (focusedAndSafe || match == Match.Text));
    // Retain the host identity and the focused role. An edit becoming an
    // opaque container must invalidate this session, even on the same HWND.
    var key = new int[1 + (host?.Length ?? 0)];
    key[0] = (int)match;
    host?.CopyTo(key, 1);
    return new EditorEvidence(key, type, anchor, permit, windowOnly: true);
  }

  [DllImport("oleacc.dll")]
  private static extern int AccessibleObjectFromWindow(IntPtr hwnd, uint id, ref Guid iid,
    [MarshalAs(UnmanagedType.Interface)] out IAccessible item);
}
