using System;
using System.Linq;
using System.Text;
using TieU.Input;
using static TieU.ForegroundLab.ClipboardLease;

namespace TieU.ForegroundLab;

internal static class PureChecks
{
  // 默认入口不实例化窗口、Dispatcher 或生产写入器，也不调用任何 Win32 API。
  internal static int Run()
  {
    int assertions = 0;
    void Check(bool passed)
    {
      if (!passed) throw new InvalidOperationException();
      assertions++;
    }

    var initial = new Stamp(10, new IntPtr(11));
    var receipt = new Stamp(19, new IntPtr(12));
    var updated = new Stamp(20, new IntPtr(13));
    var ledger = new Ledger(initial);
    Check(ledger.Observe(initial) && !ledger.Written);
    Check(ledger.Adopt(receipt, receipt) && ledger.Written);
    Check(ledger.Observe(receipt));
    var again = new Stamp(28, receipt.Owner);
    Check(ledger.Adopt(again, again) && ledger.Expected == again);
    Check(!ledger.Observe(updated));
    Check(!ledger.Observe(again) && !ledger.Adopt(receipt, receipt));
    Check(!new Ledger(default).Observe(default));
    Check(!new Ledger(initial).Observe(new Stamp(initial.Sequence, updated.Owner)));
    Check(!new Ledger(initial).Observe(new Stamp(updated.Sequence, initial.Owner)));
    Check(!new Ledger(initial).Adopt(receipt, updated));
    Check(!new Ledger(initial).Adopt(receipt, new Stamp(receipt.Sequence, updated.Owner)));
    Check(!new Ledger(initial).Adopt(receipt, new Stamp(updated.Sequence, receipt.Owner)));
    Check(!new Ledger(initial).IsCandidate(receipt, updated.Owner));
    Check(!new Ledger(initial).IsCandidate(initial, initial.Owner));
    Check(!new Ledger(initial).IsCandidate(default, IntPtr.Zero));
    var racing = new Ledger(initial);
    Check(!racing.Observe(receipt, receipt.Owner) && !racing.Revoked && !racing.Written);
    Check(racing.Adopt(receipt, receipt));
    Check(!racing.Observe(updated, receipt.Owner) && racing.Revoked);
    Check(!racing.Adopt(again, again));
    Check(new Ledger(new Stamp(1, IntPtr.Zero)).Observe(new Stamp(1, IntPtr.Zero)));
    var all = Enum.GetValues(typeof(Kind)).Cast<Kind>().ToArray();
    var text = all.Take(4).ToArray();
    var marker = all.Take(8).ToArray();
    Check(Complete(Array.Empty<Kind>(), false));
    Check(Complete(text, false));
    Check(Complete(all, false));
    Check(Complete(new[] { Kind.Png, Kind.Html, Kind.Rtf }, false));
    Check(!Complete(new[] { (Kind)999 }, false));
    Check(!Complete(text.Concat(text), false));
    Check(!Complete(all, true));
    Check(Complete(marker, true));
    foreach (var kind in marker)
    {
      Check(!Complete(marker.Where(k => k != kind), true));
      if (kind <= Kind.Locale) Check(!Complete(text.Where(k => k != kind), false));
    }

    const string token = "TieU-test-only";
    foreach (var kind in text.Take(3))
    {
      var bytes = (kind == Kind.Unicode ? Encoding.Unicode : Encoding.ASCII).GetBytes(token + '\0');
      Check(ValidBytes(kind, bytes));
      Check(ExactMarker(kind, bytes, token));
      Check(!ExactMarker(kind, bytes, token + "x"));
      Check(!ExactMarker(kind, bytes.Concat(new byte[] { 1 }).ToArray(), token));
      Check(!ValidBytes(kind, bytes.Take(bytes.Length - 1).ToArray()));
    }
    Check(!ValidBytes(Kind.Unicode, new byte[] { 1, 0, 0, 1 }));
    Check(!ExactMarker(Kind.Unicode, Encoding.Unicode.GetBytes(token + '\0').Concat(new byte[1]).ToArray(), token));
    Check(!ValidBytes(Kind.Png, Array.Empty<byte>()));
    Check(!ValidBytes(Kind.Locale, new byte[2]));
    Check(!ExactMarker(Kind.Html, new byte[4], token));
    foreach (var kind in marker.Skip(4))
    {
      Check(ExactMarker(kind, new byte[4], token));
      Check(!ExactMarker(kind, new byte[] { 1, 0, 0, 0 }, token));
    }

    Check(GlobalHotKey.TryNormalize("Ctrl+Alt+Shift+F23", out _));
    Check(!GlobalHotKey.TryNormalize("Ctrl+V", out _));
    var win10 = new Version(10, 0, 19045);
    Check(NotepadTarget.Supported(win10, true, true));
    Check(!NotepadTarget.Supported(win10, true, false));
    Check(!NotepadTarget.Supported(win10, false, true));
    Check(!NotepadTarget.Supported(new Version(10, 0, 22000), true, true));
    Check(!NotepadTarget.Supported(new Version(6, 3, 9600), true, true));
    const string one = "TieU-11111111111111111111111111111111";
    const string two = "TieU-22222222222222222222222222222222";
    Check(NotepadTarget.Tokens(one));
    Check(NotepadTarget.Tokens(one + two));
    Check(!NotepadTarget.Tokens(""));
    Check(!NotepadTarget.Tokens(one + one));
    Check(!NotepadTarget.Tokens(one + two + "x"));
    Check(!NotepadTarget.Tokens(one.Replace('1', 'g')));
    Check(!NotepadTarget.Tokens(one.Replace('1', '0')));
    Console.WriteLine("PASS PURE " + assertions);
    return 0;
  }
}
