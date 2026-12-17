using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.Services;
using TieU.Desktop.Themes;
using TieU.Input;
using TieU.Storage;
using Forms = System.Windows.Forms;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr handle, out uint pid);

  // Explicit manual mode only. No listener, personal profile, startup key or clipboard writer.
  private static int LiveHotkey(string shortcut = "F8")
  {
    var app = CreateApplication();
    _ = app.Dispatcher.BeginInvoke(new Action(async () =>
    {
      try
      {
        await ProbePress(shortcut);
        Console.WriteLine("PASS " + shortcut);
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

  private static async Task ProbePress(string shortcut)
  {
    string testId = Guid.NewGuid().ToString("N");
    string path = Path.Combine(Environment.CurrentDirectory, "out", "lab", "Key-" + testId);
    Check(!Directory.Exists(path), "folder in use");
    var files = new AppFiles(path, true);
    files.PrepareRuntime();
    using var data = new StoreQueue(files.Database);
    var options = await data.Ready;
    if (shortcut == "F8") options.Shortcut = shortcut;
    else Check(options.Shortcut == "Alt+C", "unexpected default");
    options.PauseUntil = long.MaxValue;
    Palette.Apply("light");
    using var session = new HistorySession(files, data, options);
    session.Focus.WarmUp();
    var panel = new MainWindow(session) { Title = "TieU · 面板验证" };
    panel.WarmUp();
    var start = new ProcessStartInfo(typeof(Program).Assembly.Location, "--hotkey-target")
    {
      UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true
    };
    start.EnvironmentVariables["TIEU_MANUAL_PROBE"] = testId;
    start.EnvironmentVariables["TIEU_MANUAL_CHORD"] = shortcut;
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
      Check(session.Bind(options.Shortcut, out _), options.Shortcut + " unavailable");
      if (shortcut == "Win+V")
        Check(session.SetWinV(true, out _) && session.HotKey.Current == shortcut, "Win+V unavailable");
      Console.WriteLine("READY " + shortcut);
      if (await Task.WhenAny(pressed.Task, Task.Delay(60000)) != pressed.Task || !Ours())
        throw new InvalidOperationException("no hotkey on test window");
      var elapsed = await pressed.Task;
      if (shortcut == "Win+V")
      {
        Check(session.SetWinV(false, out _) && !session.HotKey.WinVActive &&
          session.HotKey.Current == options.Shortcut, "failed to return to Alt+C");
        Console.WriteLine("Win+V released, Alt+C registered");
      }
      session.HotKey.Dispose();
      double focus = -1;
      panel.Search.GotKeyboardFocus += (_, _) => focus = elapsed.Elapsed.TotalMilliseconds;
      var pointer = PanelPlacement.CapturePointer() ?? throw new InvalidOperationException("no pointer");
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
      Console.WriteLine($"testCaret={anchor} testPointer={pointer} panel={actual}");
      var expected = PanelPlacement.GetBounds(pointer, options.Width, options.Height,
        new System.Windows.Interop.WindowInteropHelper(panel).Handle);
      Check(Math.Abs(actual.X - expected.X) <= 1 && Math.Abs(actual.Y - expected.Y) <= 1 &&
        Math.Abs(actual.Width - expected.Width) <= 1 && Math.Abs(actual.Height - expected.Height) <= 1,
        "panel must follow invocation pointer");
      Check(!actual.Contains(pointer), "pointer obscured");
      Check(panel.History.Items.Count == 0, "manual profile should be empty");
      Check(destination!.TextOnly, "plain edit format");

      // The actual key press above is timed independently. These additional
      // calls exercise the existing WPF panel and real foreground HWND, without
      // generating keyboard input, reading user contents or writing a clipboard.
      var icon = ImageCodec.FromPng(File.ReadAllBytes(@"assets\tieu-2\icon-256.png"));
      var image = new ImagePayload(icon.Png, icon.Thumbnail, icon.Width, icon.Height);
      long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
      await data.Execute(db =>
      {
        db.RecordText("贴友 · 连续唤起验证", "notepad", now);
        db.RecordImage(image, "SnippingTool", now - 1);
      });
      Check(panel.IsActive, "focus moved");
      await panel.ReloadAsync();
      Check(panel.Destination.Text.StartsWith("回贴到 ") && panel.DefaultAction.Text == "回贴", "text destination");
      panel.History.SelectedIndex = 1;
      Check(panel.Destination.Text == "仅复制" && panel.DefaultAction.Text == "复制" &&
        panel.CopyButton.Visibility == Visibility.Collapsed, "bitmap fallback");
      await Click(panel.PreviewButton);
      await Until(() => panel.Preview.Picture.Source != null, "image readiness");
      Check(panel.Preview.Default.Content as string == "复制" &&
        panel.Preview.Place.Text == "原输入框只接受文字", "preview fallback");
      await Click(panel.Back);
      for (int i = 1; i <= 6; i++)
      {
        if (!panel.IsActive || child.HasExited) throw new InvalidOperationException("focus moved");
        panel.Conceal();
        await Task.Delay(145);
        if (!Ours()) throw new InvalidOperationException("focus moved after hide");
        focus = -1;
        elapsed.Restart();
        await panel.ToggleAsync();
        await Dispatcher.Yield(DispatcherPriority.ContextIdle);
        double settled = elapsed.Elapsed.TotalMilliseconds;
        Check(panel.IsActive && panel.Search.IsKeyboardFocused && focus >= 0 && panel.Commit.IsEnabled,
          "repeat show/focus");
        Check(panel.DestinationTarget is { CanPaste: true, TextOnly: true, IsCaret: true } again &&
          again.Window == receiver && panel.History.Items.Count == 2 &&
          panel.Destination.Text.StartsWith("回贴到 "), "repeat destination");
        Console.WriteLine($"repeat={i} focusMs={focus:F2} idleMs={settled:F2}");
        await Task.Delay(155);
      }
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
    var shortcut = Environment.GetEnvironmentVariable("TIEU_MANUAL_CHORD");
    if (shortcut is not ("F8" or "Alt+C" or "Win+V")) return 2;
    using var target = new Forms.Form
    {
      Text = "TieU · 按键验证", ClientSize = new System.Drawing.Size(390, 124),
      StartPosition = Forms.FormStartPosition.CenterScreen, MaximizeBox = false
    };
    using var label = new Forms.Label
    {
      Text = $"按 {shortcut} 验证贴友唤起与定位。此窗口将自动关闭。", AutoSize = true, Left = 18, Top = 21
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
