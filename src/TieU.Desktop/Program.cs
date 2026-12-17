using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using TieU.Desktop.Services;

namespace TieU.Desktop;

internal static class Program
{
  internal const string InstanceName = @"Local\TieU.Desktop.2";
  private const string SignalName = InstanceName + ".Show";

  [DllImport("kernel32.dll")] private static extern bool SetDefaultDllDirectories(uint flags);
  [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
  private static extern int SetCurrentProcessExplicitAppUserModelID(string appId);

  [STAThread]
  private static int Main(string[] args)
  {
    bool quiet = Array.IndexOf(args, "--autostart") >= 0;
    AppFiles? files = null;
    try
    {
      SetDefaultDllDirectories(0x800 | 0x200 | 0x400);
      SetCurrentProcessExplicitAppUserModelID("TieU.Desktop.2");
      using var mutex = new Mutex(true, InstanceName, out bool first);
      if (!first)
      {
        if (!quiet)
        {
          // An installer may temporarily hold the same mutex. Never start a second listener.
          for (int i = 0; i < 10; i++)
          {
            if (EventWaitHandle.TryOpenExisting(SignalName, out var existing))
            {
              using (existing) existing.Set();
              break;
            }
            Thread.Sleep(45);
          }
        }
        return 0;
      }
      try
      {
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, SignalName);
        files = AppFiles.Discover();
        var app = new App();
        app.InitializeComponent();
        return app.RunDesktop(files, quiet, signal);
      }
      finally { mutex.ReleaseMutex(); }
    }
    catch (Exception e)
    {
      files?.Log("desktop.start", e);
      if (!quiet)
        MessageBox.Show("贴友未能启动。请确认程序已完整解压到本地可写目录，并检查数据目录权限。", "贴友",
          MessageBoxButton.OK, MessageBoxImage.Warning);
      return 1;
    }
  }
}
