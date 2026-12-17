using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace TieU.Desktop.Services;

internal sealed class AppFiles
{
  public string DataDirectory { get; }
  public string Database => Path.Combine(DataDirectory, "history.sqlite3");
  public string Backups => Path.Combine(DataDirectory, "Backups");
  public bool Portable { get; }

  public AppFiles(string dataDirectory, bool portable)
  {
    DataDirectory = Path.GetFullPath(dataDirectory);
    Portable = portable;
    CheckDirectory(DataDirectory);
  }

  public static AppFiles Discover()
  {
    string root = AppDomain.CurrentDomain.BaseDirectory;
    bool portable = File.Exists(Path.Combine(root, "portable.flag"));
    string data = portable ? Path.Combine(root, "Data") :
      Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TieU");
    return new AppFiles(data, portable);
  }

  private static void CheckDirectory(string path)
  {
    if (path.StartsWith(@"\\", StringComparison.Ordinal) || !Path.IsPathRooted(path))
      throw new IOException("仅支持本地目录");
    var info = Directory.CreateDirectory(path);
    if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
      throw new IOException("不支持链接目录");
  }

  public string BackupPath(string label)
  {
    CheckDirectory(Backups);
    return Path.Combine(Backups, $"贴友-{label}-{DateTime.Now:yyyyMMdd-HHmmss-fff}.sqlite3");
  }

  public void OpenFolder()
  {
    CheckDirectory(DataDirectory);
    using var process = Process.Start(new ProcessStartInfo("explorer.exe", "\"" + DataDirectory + "\"")
    {
      FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"),
      UseShellExecute = false
    });
  }

  // No message, stack trace, path, query, source application or clipboard text in the log.
  public void Log(string stage, Exception? error = null)
  {
    try
    {
      lock (this)
      {
        string path = Path.Combine(DataDirectory, "status.log");
        var log = new FileInfo(path);
        if (log.Exists && ((log.Attributes & FileAttributes.ReparsePoint) != 0 || log.Length > 96 * 1024))
          return;
        File.AppendAllText(path, $"{DateTime.UtcNow:O} 2.0.0 {stage} {error?.GetType().Name} {error?.HResult:X8}\r\n",
          new UTF8Encoding(false));
      }
    }
    catch (Exception) { /* Logging cannot be allowed to interrupt error handling. */ }
  }
}
