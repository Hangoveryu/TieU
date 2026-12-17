using System;
using System.Globalization;
using System.Windows.Forms;

namespace TieU.ForegroundLab;

internal enum TestMode { Foreground, Notepad, FocusOnly }

internal static class Program
{
  [STAThread]
  private static int Main(string[] args)
  {
    try
    {
      if (args.Length == 0) return PureChecks.Run();
      if (args.Length != 1) return 2;
      switch (args[0])
      {
        case "--preflight":
          var probe = new NativeWindow();
          probe.CreateHandle(new CreateParams { Parent = new IntPtr(-3) });
          try
          {
            using var lease = ClipboardLease.Acquire(probe.Handle);
            if (lease.Restore() != RestoreResult.Unchanged) return 3;
            Console.WriteLine("PASS PREFLIGHT");
            return 0;
          }
          finally { probe.DestroyHandle(); }
        case "--controlled-foreground":
        case "--controlled-notepad":
        case "--focus-only":
          var mode = args[0] switch
          {
            "--controlled-notepad" => TestMode.Notepad,
            "--focus-only" => TestMode.FocusOnly,
            _ => TestMode.Foreground
          };
          if (mode == TestMode.Notepad && !NotepadTarget.IsSupportedNow())
          {
            Console.Error.WriteLine("REFUSED PLATFORM");
            return 3;
          }
          Application.EnableVisualStyles();
          using (var panel = new Panel(mode))
          {
            Application.Run(panel);
            return panel.Success ? 0 : 1;
          }
        case "--controlled-child":
          if (!Console.IsInputRedirected || !Console.IsOutputRedirected ||
              !Guid.TryParseExact(Environment.GetEnvironmentVariable(Native.Session), "N", out var secret)) return 2;
          string[] hello = (Console.ReadLine() ?? "").Split(' ');
          if (hello.Length != 3 || hello[0] != secret.ToString("N") ||
              !uint.TryParse(hello[1], out uint parent) ||
              !long.TryParse(hello[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long panelId)) return 2;
          var handle = new IntPtr(panelId);
          if (!Native.IsPanel(handle, parent, hello[0])) return 2;
          Application.EnableVisualStyles();
          using (var editor = new Editor(handle, parent, hello[0])) Application.Run(editor);
          return 0;
        default: return 2;
      }
    }
    catch (ClipboardRefused e) { Console.Error.WriteLine("REFUSED " + e.Reason); return 3; }
    catch { Console.Error.WriteLine("FAIL TEST"); return 1; }
  }
}
