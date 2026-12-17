using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;

namespace TieU.Input.Tests;

internal static partial class Program
{
  private static void Shortcuts()
  {
    foreach (var row in new[] {
      (" control +shift+ z ", "Ctrl+Shift+Z"), ("alt + CTRL + k", "Ctrl+Alt+K"),
      ("Alt+R", "Alt+R"), ("alt+c", "Alt+C"), ("ctrl+4", "Ctrl+4"), ("f8", "F8"), ("Alt+F23", "Alt+F23"),
      ("Shift+F9", "Shift+F9"), ("shift+alt+Ctrl+1", "Ctrl+Alt+Shift+1")
    })
      Check(GlobalHotKey.TryNormalize(row.Item1, out string norm) && norm == row.Item2, $"normalize {row.Item2}");

    string[] bad = { "", "C", "7", "Ctrl", "Ctrl+Ctrl+S", "X+Ctrl", "Ctrl++K", "Alt+",
      "F0", "F00", "F01", "F12", "Ctrl+F12", "F25", "F100", "Ctrl+C", "Control+V", "Ctrl+X",
      "F2", "F5", "Shift+F10", "Ctrl+M", "Ctrl+0", "Ctrl+1", "Ctrl+P", "Ctrl+F",
      "Ctrl+Shift+V", "Ctrl+Shift+C", "Shift+S", "Alt+1", "Alt+F4", "Win+2", "Ctrl+中",
      "Ctrl+F１２", "Ctrl+Space", "Ctrl+\n+R", "Ctrl+S", "Ctrl+Z", "Ctrl+A", "Ctrl+Alt+V",
      "Win+V", "Ctrl+F3\0", "Alt+\tK", new string('f', 5000) };
    foreach (string item in bad)
      if (GlobalHotKey.TryNormalize(item, out string text) || text.Length != 0) throw new Exception("reserved chord accepted");
    Check(true, $"reject {bad.Length} ambiguous, reserved or invalid shortcuts");

    var leases = new Dictionary<int, uint>();
    int calls = 0;
    bool refuseRelease = false;
    var binding = new HotKeyBinding((id, chord) =>
    {
      calls++;
      if ((chord >> 16) == 'Q') return 1409;
      if ((chord >> 16) == 'W') return 1459;
      leases.Add(id, chord);
      return 0;
    }, id => (!refuseRelease || id != 1) && leases.Remove(id));
    Check(!binding.Matches(0, 0) && binding.Current == null, "ignore unregistered messages");
    Check(binding.Change("Ctrl+Shift+Z", out string error) && error.Length == 0 &&
      binding.Matches(1, ('Z' << 16) | 6) && !binding.Matches(1, ('V' << 16) | 6), "matching hotkey message only");
    Check(binding.Change("Shift+Ctrl+Z", out _) && calls == 1, "unchanged binding is idempotent");
    Check(!binding.Change("Alt+Q", out error) && error.Contains("占用") && leases.Count == 1 &&
          binding.Current == "Ctrl+Shift+Z", "conflict preserves earlier binding");
    Check(!binding.Change("Alt+W", out error) && !error.Contains("占用") &&
          binding.Current == "Ctrl+Shift+Z", "distinguish unsupported registration");
    Check(!binding.Change("Ctrl+C", out _) && calls == 3, "invalid shortcut skips native call");
    refuseRelease = true;
    Check(!binding.Change("Alt+K", out _) && leases.Count == 1 && binding.Current == "Ctrl+Shift+Z",
      "undo provisional registration on release failure");
    refuseRelease = false;
    Check(binding.Change("Alt+K", out _) && !binding.Matches(1, ('Z' << 16) | 6) && leases.Count == 1,
      "ignore stale posted hotkey");
    binding.Release();
    binding.Release();
    Check(leases.Count == 0 && binding.Current == null, "release is idempotent");
    var gesture = new WinVGesture();
    for (int flags = 0; flags < 64; flags++)
    {
      bool Held(int key) => (flags & key) != 0;
      Check(WinVGesture.IsShortcut(Held(1), Held(2), Held(4), Held(8), Held(16), Held(32)) ==
        (flags is 1 or 2 or 3), "only unmodified left/right Win + a fresh V");
    }
    Check(gesture.Update(true, false) == WinVAction.Pass && gesture.Update(false, false) == WinVAction.Pass,
      "ordinary V passes through");
    Check(gesture.Update(true, true) == WinVAction.Summon && gesture.Update(true, true) == WinVAction.Suppress,
      "one activation per press");
    Check(gesture.Update(true, false) == WinVAction.Suppress && gesture.Update(false, false) == WinVAction.Suppress,
      "hold V past Win release");
    Check(gesture.Update(false, true) == WinVAction.Pass && gesture.Update(true, true) == WinVAction.Summon,
      "second Win+V after release");
  }

  private static void Geometry()
  {
    var work = new Rectangle(-1920, 0, 1920, 1040);
    var below = PanelPlacement.Place(new Point(-1725, 150), work, 380, 520, 144);
    Check(below == new Rectangle(-1707, 168, 570, 780), "150 percent negative monitor preserves global origin");
    var above = PanelPlacement.Place(new Point(-40, 1000), work, 380, 520, 120);
    Check(above.Right == -55 && above.Bottom == 985, "125 percent fits above and left");
    var fallback = PanelPlacement.Place(null, work, 404, 536, 96);
    Check(fallback.Bottom == 1024 && fallback.Right == -16, "pointer unavailable uses bottom right");
    var stale = PanelPlacement.Place(new Point(-500, -5000), work, 380, 520, 96);
    Check(work.Contains(stale), "detached monitor stale pointer stays on screen");
    var invalidSize = PanelPlacement.Place(null, work, double.NaN, double.PositiveInfinity, 0);
    Check(invalidSize.Width == 414 && invalidSize.Height == 544, "safe invalid dimension defaults");
    int iterations = 0;
    foreach (uint dpi in new uint[] { 96, 120, 144, 168, 192 })
    foreach (int x in new[] { -2440, -1, 0, 1920 })
    foreach (int y in new[] { -1200, 0, 180 })
    foreach (int size in new[] { 1, 100, 456, 780, 1070 })
    foreach (int dx in new[] { -150, 0, 120, 500, 2500 })
    foreach (int dy in new[] { -20, 0, 200, 550, 1200 })
    {
      var area = new Rectangle(x, y, size, size);
      var bounds = PanelPlacement.Place(new Point(x + dx, y + dy), area, 380, 520, dpi);
      if (!area.Contains(bounds) || bounds.Width < 1 || bounds.Height < 1) throw new Exception("escaped work area");
      iterations++;
    }
    Check(iterations == 7500, "7500 simulated bounds");
  }

  private static void Classification()
  {
    foreach (string name in new[] { "pwsh", "CMD", "WindowsTerminal", "OpenConsole", "PuTTY", "mstsc", "Bitwarden" })
      Check(WindowsFocusSystem.IsExcluded(name, "EDIT"), $"reject {name}");
    Check(WindowsFocusSystem.IsExcluded("unknown", "ConsoleWindowClass") &&
      WindowsFocusSystem.IsExcluded("unknown", "CASCADIA_HOSTING_WINDOW_CLASS"), "terminal window classes");
    Check(WindowsFocusSystem.LooksLikeTerminal("xterm-helper-textarea") &&
      WindowsFocusSystem.LooksLikeTerminal("TermControl") && WindowsFocusSystem.LooksLikeTerminal("terminal-input"),
      "terminal-like embedded classes");
    Check(!WindowsFocusSystem.IsExcluded("notepad", "Edit"), "ordinary editor process");
    Check(WindowsFocusSystem.IsNativeEditor("Edit") && WindowsFocusSystem.IsNativeEditor("RICHEDIT50W") &&
      !WindowsFocusSystem.IsNativeEditor("NonEditable") && !WindowsFocusSystem.IsNativeEditor("ComboBox"),
      "native edit class allow-list");
    Check(WindowsFocusSystem.IsPlainEdit("EDIT") && WindowsFocusSystem.IsPlainEdit("WindowsForms10.EDIT.app.0") &&
      !WindowsFocusSystem.IsPlainEdit("RichEdit50W") && !WindowsFocusSystem.IsPlainEdit("WindowsForms10.RichEdit50W.app.0"),
      "plain text controls cannot accept a bitmap");
    Check(Marshal.SizeOf<Native.Key>() == 40 && Marshal.SizeOf<Native.GuiInfo>() == 72,
      "x64 INPUT and GUITHREADINFO layout");
  }
}
