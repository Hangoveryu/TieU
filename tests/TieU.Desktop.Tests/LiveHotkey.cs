using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using TieU.Desktop.Services;
using TieU.Desktop.Themes;
using Forms = System.Windows.Forms;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);

  // Explicit manual mode only. No listener, personal profile, startup key or clipboard writer.
  private static int LiveHotkey()
  {
    var app = CreateApplication();
    _ = app.Dispatcher.BeginInvoke(new Action(async () =>
    {
      try
      {
        await ProbePress();
        Console.WriteLine("PASS WM_HOTKEY");
        app.Shutdown(0);
      }
      catch (Exception ex)
      {
        Console.Error.WriteLine("STOP " + ex.GetType().Name + (ex is InvalidOperationException ? " " + ex.Message : ""));
        app.Shutdown(1);
      }
    }));
    return app.Run();
  }

  private static async Task ProbePress()
  {
    string testId = Guid.NewGuid().ToString("N");
    string path = Path.Combine(Environment.CurrentDirectory, "out", "lab", "Key-" + testId);
    Check(!Directory.Exists(path), "folder in use");
    var files = new AppFiles(path, true);
    using var data = new StoreQueue(files.Database);
    var options = await data.Ready;
    options.Shortcut = "F8";
    options.PauseUntil = long.MaxValue;
    Palette.Apply("light");
    using var session = new HistorySession(files, data, options);
    var panel = new MainWindow(session) { Title = "TieU · 面板验证" };
    panel.WarmUp();
    var start = new ProcessStartInfo(typeof(Program).Assembly.Location, "--hotkey-target")
    {
      UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
    };
    start.EnvironmentVariables["TIEU_MANUAL_PROBE"] = testId;
    using var child = Process.Start(start) ?? throw new InvalidOperationException("target failed");
    try
    {
      child.StandardInput.WriteLine(testId);
      string? line = await child.StandardOutput.ReadLineAsync();
      if (!long.TryParse(line, out long hwnd) || child.HasExited) throw new InvalidOperationException("no target");
      var receiver = new IntPtr(hwnd);
      bool Ours() => !child.HasExited && GetForegroundWindow() == receiver &&
        GetWindowThreadProcessId(receiver, out uint pid) != 0 && pid == (uint)child.Id;
      var pressed = new TaskCompletionSource<Stopwatch>(TaskCreationOptions.RunContinuationsAsynchronously);
      session.HotKey.Pressed += () =>
      {
        if (Ours()) pressed.TrySetResult(Stopwatch.StartNew());
      };
      Check(session.Bind(options.Shortcut, out _), "F8 unavailable");
      Console.WriteLine("READY F8");
      if (await Task.WhenAny(pressed.Task, Task.Delay(60000)) != pressed.Task || !Ours())
        throw new InvalidOperationException("no hotkey on test window");
      var elapsed = await pressed.Task;
      session.HotKey.Dispose();
      double focus = -1;
      panel.Search.GotKeyboardFocus += (_, _) => focus = elapsed.Elapsed.TotalMilliseconds;
      await panel.ToggleAsync();
      await Dispatcher.Yield(DispatcherPriority.ContextIdle);
      var destination = panel.DestinationTarget;
      Console.WriteLine($"visible={panel.IsVisible} active={panel.IsActive} focus={panel.Search.IsKeyboardFocused} " +
        $"target={destination?.Window == receiver} ready={destination?.CanPaste} caret={destination?.IsCaret} " +
        $"focusMs={focus:F2} idleMs={elapsed.Elapsed.TotalMilliseconds:F2}");
      var anchor = destination?.Anchor;
      Check(panel.IsVisible && panel.IsActive && panel.Search.IsKeyboardFocused && focus >= 0, "show/focus failed");
      Check(destination?.CanPaste == true && destination.Window == receiver && anchor.HasValue, "target");
      // This fixture uses a 96 DPI main screen. Transform WPF coordinates before comparison.
      var corner = panel.PointToScreen(new System.Windows.Point(0, 0));
      var end = panel.PointToScreen(new System.Windows.Point(panel.ActualWidth, panel.ActualHeight));
      var actual = Rectangle.FromLTRB((int)corner.X, (int)corner.Y, (int)end.X, (int)end.Y);
      Console.WriteLine($"testCaret={anchor} panel={actual}");
      Check(!actual.IntersectsWith(anchor!.Value), "caret obscured");
      Check(panel.History.Items.Count == 0, "manual profile should be empty");
      await Task.Delay(15000);
    }
    finally
    {
      panel.Release();
      panel.Close();
      child.StandardInput.Close();
      if (!child.WaitForExit(2500)) Console.WriteLine("waiting for target timeout");
      await data.CloseAsync();
    }
  }

  private static int HotkeyTarget()
  {
    if (!Console.IsInputRedirected || !Console.IsOutputRedirected ||
      !Guid.TryParseExact(Environment.GetEnvironmentVariable("TIEU_MANUAL_PROBE"), "N", out var nonce) ||
      Console.ReadLine() != nonce.ToString("N")) return 2;
    Forms.Application.EnableVisualStyles();
    using var target = new Forms.Form
    {
      Text = "TieU · 按键验证", ClientSize = new System.Drawing.Size(390, 124),
      StartPosition = Forms.FormStartPosition.CenterScreen, MaximizeBox = false
    };
    using var label = new Forms.Label
    {
      Text = "按 F8 验证贴友唤起与定位。此窗口将自动关闭。", AutoSize = true, Left = 18, Top = 21
    };
    using var editor = new Forms.TextBox { Left = 20, Top = 60, Width = 350, ShortcutsEnabled = false };
    target.Controls.Add(label);
    target.Controls.Add(editor);
    target.Shown += async (_, _) =>
    {
      editor.Focus();
      Console.WriteLine(target.Handle.ToInt64());
      await Task.WhenAny(Task.Run(Console.ReadLine), Task.Delay(84000));
      if (!target.IsDisposed) target.Close();
    };
    Forms.Application.Run(target);
    return 0;
  }
}
