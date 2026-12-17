using System;
using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Text;
using TieU.Storage;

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

  public static (string Path, bool Portable) Locate()
  {
    string root = AppDomain.CurrentDomain.BaseDirectory;
    bool portable;
    try
    {
      var flags = File.GetAttributes(Path.Combine(root, "portable.flag"));
      if ((flags & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
        throw new InvalidDataException("便携标记无效");
      portable = true;
    }
    catch (FileNotFoundException) { portable = false; }
    string data = portable ? Path.Combine(root, "Data") :
      Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TieU");
    if (!Path.IsPathRooted(data)) throw new IOException("没有可用的本地目录");
    return (Path.GetFullPath(data), portable);
  }

  private static void CheckDirectory(string path)
  {
    // Validate every existing ancestor before creating or writing anything.
    StoreFiles.LocalPath(Path.Combine(path, "history.sqlite3"));
    var info = Directory.CreateDirectory(path);
    if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
      throw new IOException("不支持链接目录");
  }

  internal void PrepareRuntime()
  {
    // The CLR records method identifiers for JIT on later launches. No user history
    // is passed to it. If the cache cannot be trusted, startup still works without it.
    if (Environment.ProcessorCount < 2) return;
    try
    {
      string directory = Path.Combine(DataDirectory, "Runtime");
      string name = "desktop-" + typeof(AppFiles).Module.ModuleVersionId.ToString("N") + ".profile";
      CheckDirectory(directory);
      string file = Path.Combine(directory, name);
      if (StoreFiles.Inspect(file, true))
      {
        using var profile = StoreFiles.ReadFile(file);
        if (profile.Length is < 16 or > 1048576) return;
      }
      ProfileOptimization.SetProfileRoot(directory);
      ProfileOptimization.StartProfile(name);
    }
    catch (Exception) { /* Optional optimization. No retry and no launch error. */ }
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
