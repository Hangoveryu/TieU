using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using TieU.Desktop.Services;
using TieU.Desktop.Themes;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  [DllImport("user32")] private static extern int GetGuiResources(IntPtr process, int flags);

  private static int RunSoak(int minutes)
  {
    var files = new AppFiles(Folder, true);
    using var activation = new EventWaitHandle(false, EventResetMode.AutoReset);
    files.PrepareRuntime();
    using var data = new StoreQueue(files.Database);
    var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
    app.DispatcherUnhandledException += (_, e) =>
    {
      Log.WriteLine("WPF: " + e.Exception);
      e.Handled = true;
      app.Shutdown(1);
    };
    _ = app.Dispatcher.BeginInvoke(new Action(async () =>
    {
      try
      {
        var startup = Stopwatch.StartNew();
        while ((app.MainWindow is not MainWindow active || !active.IsVisible || active.Stats.Text.Length == 0)
          && startup.ElapsedMilliseconds < 20000)
          await Task.Delay(50);
        if (app.MainWindow is not MainWindow panel || !panel.IsVisible) throw new TimeoutException("No panel");
        panel.Conceal();
        File.WriteAllText(Path.Combine(Folder, "started"), "ok");
        await Exercise(panel, minutes);
        Log.WriteLine("PASS soak " + minutes + " minutes, " + _checks + " checks");
        app.Shutdown(0);
      }
      catch (Exception ex) { Log.WriteLine(ex); app.Shutdown(1); }
    }));
    return app.RunDesktop(files, false, activation, data);
  }

  private static async Task Exercise(MainWindow panel, int minutes)
  {
    using var process = Process.GetCurrentProcess();
    using var stats = new StreamWriter(Path.Combine(Folder, "soak.csv")) { AutoFlush = true };
    stats.WriteLine("elapsed,round,rows,openMs,workingMiB,privateMiB,managedMiB,cpuMs,handles,gdi,user");
    var age = Stopwatch.StartNew();
    int i = 0;
    while (age.Elapsed.TotalMinutes < minutes)
    {
      i++;
      var timer = Stopwatch.StartNew();
      await panel.OpenAsync(false);
      await Dispatcher.Yield(DispatcherPriority.ContextIdle);
      panel.UpdateLayout();
      double openMs = timer.Elapsed.TotalMilliseconds;
      int count = panel.History.Items.Count;
      Check(panel.IsVisible && (count > 0 || i == 1), "list visible");
      if (count > 2)
      {
        KeyPress(panel, Key.Down);
        Check(panel.History.SelectedIndex == 1 && panel.PreviewButton.IsEnabled, "row 2 remains actionable, round " + i);
        if (i % 3 == 0)
        {
          panel.Search.Text = "贴友测试";
          await Until(() => panel.Word == "贴友测试", "soak query");
          Check(panel.History.Items.Count > 0, "text found");
        }
        if (i % 5 == 0)
        {
          int expected = i % 3 == 0 ? 0 : 1;
          Check(panel.History.SelectedIndex == expected, "stable selection before preview, round " + i);
          await Click(panel.PreviewButton);
          await Until(() => panel.Preview.IsVisible, "preview in soak");
          await Task.Delay(120);
          await Click(panel.Back);
        }
        if (i % 6 == 0)
        {
          await Click(panel.SettingsButton);
          await Click(panel.Options.PrivacyTab);
          await Click(panel.Options.DataTab);
          await Click(panel.Back);
        }
      }
      await Task.Delay(180);
      panel.Conceal();
      Check(!panel.IsVisible && panel.History.Items.Count == 0 && panel.Preview.Editor.Text.Length == 0,
        "cleared when hidden");
      await Task.Delay(260);
      process.Refresh();
      stats.WriteLine(string.Format(CultureInfo.InvariantCulture,
        "{0:F3},{1},{2},{3:F3},{4:F3},{5:F3},{6:F3},{7:F2},{8},{9},{10}",
        age.Elapsed.TotalSeconds, i, count, openMs, process.WorkingSet64 / 1048576d,
        process.PrivateMemorySize64 / 1048576d, GC.GetTotalMemory(false) / 1048576d,
        process.TotalProcessorTime.TotalMilliseconds, process.HandleCount,
        GetGuiResources(process.Handle, 0), GetGuiResources(process.Handle, 1)));
      int next = Math.Min(i * 10000, minutes * 60000);
      await Task.Delay(Math.Max(1, next - (int)age.ElapsedMilliseconds));
    }
    Check(i >= minutes * 6, "missed hide/show cycle");
  }
}
