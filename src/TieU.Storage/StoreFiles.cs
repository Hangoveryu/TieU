using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TieU.Storage;

internal static class StoreFiles
{
  static readonly string[] Sidecars = { "-journal", "-wal", "-shm" };

  internal static string LocalPath(string raw)
  {
    if (string.IsNullOrWhiteSpace(raw) || raw.Length < 4 || raw[1] != ':'
      || !(raw[2] == '\\' || raw[2] == '/') || raw.IndexOf(':', 2) >= 0
      || !((raw[0] >= 'a' && raw[0] <= 'z') || (raw[0] >= 'A' && raw[0] <= 'Z')))
      throw new ArgumentException("请选择本地绝对路径。");
    string path = Path.GetFullPath(raw);
    if (string.IsNullOrEmpty(Path.GetFileName(path)) || new DriveInfo(path.Substring(0, 3)).DriveType == DriveType.Network)
      throw new ArgumentException("请指定本地文件。");
    foreach (string suffix in Sidecars)
      if (path.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        throw new ArgumentException("不能使用 SQLite 日志文件名。");
    // 从盘符向下检查。遇到目录跳转时，连下一层的文件属性也不要读取。
    var parents = new Stack<string>();
    for (string? dir = Path.GetDirectoryName(path); dir != null; dir = Path.GetDirectoryName(dir)) parents.Push(dir);
    foreach (var dir in parents)
      if (Exists(dir, out var attributes) && (attributes & FileAttributes.Directory) == 0)
        throw new InvalidDataException("目录无效。");
    return path;
  }

  static bool Exists(string path, out FileAttributes attributes)
  {
    // 正常关闭后日志通常不存在。直接区分未找到与拒绝访问，避免用异常实现常规分支。
    uint result = GetFileAttributesW(path);
    attributes = 0;
    if (result == uint.MaxValue)
    {
      int code = Marshal.GetLastWin32Error();
      if (code == 2 || code == 3) return false;
      if (code == 5) throw new UnauthorizedAccessException("没有访问数据库目录的权限。");
      throw new IOException("无法检查数据库目录。");
    }
    attributes = (FileAttributes)result;
    if ((attributes & FileAttributes.ReparsePoint) != 0)
      throw new InvalidDataException("请使用实际目录中的文件。");
    return true;
  }

  internal static bool Inspect(string path, bool standalone)
  {
    bool exists = Exists(path, out var attrs);
    if ((attrs & FileAttributes.Directory) != 0) throw new InvalidDataException("路径指向目录。");
    if (!standalone && (attrs & FileAttributes.ReadOnly) != 0)
      throw new UnauthorizedAccessException("当前数据库不可写。");
    foreach (string suffix in Sidecars)
    {
      if (!Exists(path + suffix, out attrs)) continue;
      if (standalone || !exists || (attrs & FileAttributes.Directory) != 0)
        throw new InvalidDataException("发现未合并的数据库日志，请先正常关闭来源程序并使用独立备份。");
      using var check = ReadFile(path + suffix, FileShare.ReadWrite | FileShare.Delete);
    }
    return exists;
  }

  internal static void RejectWal(string path)
  {
    // 回滚日志格式的独立备份不能接管同名旧库的 WAL。保留原件与日志供用户恢复。
    if (Exists(path + "-wal", out _) || Exists(path + "-shm", out _))
      throw new InvalidDataException("独立备份旁存在不匹配的日志，请在空目录中恢复。");
  }

  internal static FileStream ReadFile(string path, FileShare sharing = FileShare.Read)
  {
    if (!Exists(path, out var attributes) || (attributes & FileAttributes.Directory) != 0)
      throw new FileNotFoundException("找不到指定文件。");
    var file = new FileStream(path, FileMode.Open, FileAccess.Read, sharing);
    try
    {
      // 以实际打开的句柄核对目标，拦截路径检查之后被替换的链接及多硬链接文件。
      var buffer = new StringBuilder(32768);
      if (GetFinalPathNameByHandleW(file.SafeFileHandle, buffer, buffer.Capacity, 0) == 0
        || !string.Equals(buffer.ToString(), @"\\?\" + path, StringComparison.OrdinalIgnoreCase)
        || !GetFileInformationByHandle(file.SafeFileHandle, out var info) || info.Links != 1)
        throw new InvalidDataException("拒绝读取重定向文件。");
      return file;
    }
    catch
    {
      file.Dispose();
      throw;
    }
  }

  internal static byte[] Header(FileStream file)
  {
    var header = new byte[100];
    if (file.Length < 512 || file.Read(header, 0, header.Length) != header.Length
      || Encoding.ASCII.GetString(header, 0, 16) != "SQLite format 3\0")
      throw new InvalidDataException("不是有效的 SQLite 数据库。");
    return header;
  }

  internal static void CreateFile(string destination, Action<string> write)
  {
    if (Inspect(destination, true)) throw new IOException("目标文件已经存在。");
    string parent = Path.GetDirectoryName(destination)!;
    Directory.CreateDirectory(parent);
    string temp = Path.Combine(parent, ".tieu-" + Guid.NewGuid().ToString("N") + ".tmp");
    using (File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
    try
    {
      write(temp);
      if (!Inspect(temp, true)) throw new IOException("文件创建失败。");
      File.Move(temp, destination);
    }
    finally
    {
      // 临时文件仅属于这一次创建。任何错误都不能替换用户已存在的目标。
      RemoveTemp(temp);
      foreach (string suffix in Sidecars) RemoveTemp(temp + suffix);
    }
  }

  static void RemoveTemp(string path)
  {
    try { File.Delete(path); }
    catch (IOException) { }
    catch (UnauthorizedAccessException) { }
  }

  [StructLayout(LayoutKind.Sequential)]
  struct FileInfoNative
  {
    public uint Attributes, CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
    public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
  }

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
  static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder filePath, int capacity, uint flags);

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
  static extern uint GetFileAttributesW(string path);

  [DllImport("kernel32.dll", ExactSpelling = true)]
  static extern bool GetFileInformationByHandle(SafeFileHandle handle, out FileInfoNative info);
}
