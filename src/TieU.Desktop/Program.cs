using System;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using TieU.Capture;
using TieU.Desktop.Services;

namespace TieU.Desktop;

internal static class Program
{
  internal const string InstanceName = @"Local\TieU.Desktop.2";
  // One capture owner per Windows session. A request for a different portable profile
  // must never expose the running installation's history or start a second listener.
  internal static string SignalName(string directory)
  {
    using var hash = SHA256.Create();
    byte[] digest = hash.ComputeHash(Encoding.UTF8.GetBytes(directory));
    return InstanceName + ".Show." + BitConverter.ToString(digest).Replace("-", "");
  }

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
      uint? startupSequence = quiet ? ClipboardWriter.CurrentSequence : null;
      SetCurrentProcessExplicitAppUserModelID("TieU.Desktop.2");
      var location = AppFiles.Locate();
      string signalName = SignalName(location.Path);
      using var mutex = new Mutex(true, InstanceName, out bool first);
      if (!first)
      {
        if (!quiet)
        {
          // An installer may temporarily hold the same mutex. Never start a second listener.
          for (int i = 0; i < 10; i++)
          {
            if (EventWaitHandle.TryOpenExisting(signalName, out var existing))
            {
              using (existing) existing.Set();
              return 0;
            }
            Thread.Sleep(45);
          }
          MessageBox.Show("另一份贴友或安装程序正在运行。请先从托盘退出贴友，或等安装结束后再试。",
            "贴友", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        return 0;
      }
      try
      {
        using var signal = new EventWaitHandle(false, EventResetMode.AutoReset, signalName);
        files = new AppFiles(location.Path, location.Portable);
        using var profile = files.TryAcquireProfile();
        if (profile == null)
        {
          if (!quiet)
            MessageBox.Show("这份历史正在其他 Windows 会话中使用。请先在那里退出贴友，再重新打开。",
              "贴友", MessageBoxButton.OK, MessageBoxImage.Information);
          return 2;
        }
        files.PrepareRuntime();
        using var data = new StoreQueue(files.Database);
        var app = new App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        return app.RunDesktop(files, quiet, signal, data, startupSequence);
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
