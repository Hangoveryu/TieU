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

  // The activation mutex is session-local. Two logons can still refer to
  // the same portable directory with incompatible capture and expiry rules.
  // Hold an exclusive, empty file for the full store lifetime. Windows closes
  // the handle after a crash, so the file is reusable and never needs unlinking.
  public FileStream? TryAcquireProfile()
  {
    string path = StoreFiles.LocalPath(Path.Combine(DataDirectory, "history.lock"));
    try
    {
      if (!StoreFiles.Inspect(path, true))
        return new FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
      var lease = StoreFiles.ReadFile(path, FileShare.None);
      try
      {
        if (lease.Length != 0) throw new InvalidDataException("数据目录占用标记异常");
        return lease;
      }
      catch { lease.Dispose(); throw; }
    }
    catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33 or 80 or 183) { return null; }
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
        string path = StoreFiles.LocalPath(Path.Combine(DataDirectory, "status.log"));
        // Hold the checked handle without delete sharing while opening for append.
        using var guard = StoreFiles.Inspect(path, true) ? StoreFiles.ReadFile(path, FileShare.ReadWrite) : null;
        if (guard?.Length > 96 * 1024) return;
        using var output = new FileStream(path, guard == null ? FileMode.CreateNew : FileMode.Open,
          FileAccess.Write, FileShare.Read);
        output.Seek(0, SeekOrigin.End);
        using var log = new StreamWriter(output, new UTF8Encoding(false));
        string version = typeof(AppFiles).Assembly.GetName().Version.ToString(3);
        log.WriteLine($"{DateTime.UtcNow:O} {version} {stage} {error?.GetType().Name} {error?.HResult:X8}");
      }
    }
    catch (Exception) { /* Logging cannot be allowed to interrupt error handling. */ }
  }
}
