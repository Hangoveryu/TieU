using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using SQLitePCL;

namespace TieU.Storage;

internal static class NativeSqlite
{
  const string Dll = "sqlite3.dll";
  const string ExpectedHash = "1F6993A4EB45403B6BF7145A1F08193634AEA21B69B84EE8CE5CE2861E7AC94D";
  const uint SearchDllDirectory = 0x100;
  const uint SearchSystem32 = 0x800;
  static readonly Lazy<IntPtr> Module = new(Load);

  // 保留模块到进程退出，避免 SQLitePCLRaw 的导入函数指针在连接释放后失效。
  internal static void Initialize() => _ = Module.Value;

  static IntPtr Load()
  {
    string path = Path.GetFullPath(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, Dll));
    if (!Environment.Is64BitProcess || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
      throw new InvalidDataException("数据库组件架构或位置异常。");
    using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    using var sha = new SHA256Cng();
    if (BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "") != ExpectedHash)
      throw new InvalidDataException("数据库组件校验失败。");

    // provider 依名称解析模块。先拒绝其他目录已加载的同名库，再从已校验的绝对路径加载。
    IntPtr prior = GetModuleHandleW(Dll);
    if (prior != IntPtr.Zero) VerifyPath(prior, path);
    IntPtr current = LoadLibraryExW(path, IntPtr.Zero, SearchDllDirectory | SearchSystem32);
    VerifyPath(current, path);
    if (GetModuleHandleW(Dll) != current)
      throw new InvalidDataException("数据库组件冲突。");
    raw.SetProvider(new SQLite3Provider_sqlite3());
    raw.FreezeProvider();
    if (raw.sqlite3_libversion_number() != 3055000)
      throw new InvalidDataException("数据库组件版本不匹配。");
    return current;
  }

  static void VerifyPath(IntPtr module, string expected)
  {
    var buffer = new StringBuilder(32768);
    if (module == IntPtr.Zero || GetModuleFileNameW(module, buffer, buffer.Capacity) == 0
      || !string.Equals(buffer.ToString(), expected, StringComparison.OrdinalIgnoreCase))
      throw new InvalidDataException("无法从程序目录加载数据库组件。");
  }

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
  static extern IntPtr GetModuleHandleW(string name);

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
  static extern IntPtr LoadLibraryExW(string fileName, IntPtr file, uint flags);

  [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
  static extern int GetModuleFileNameW(IntPtr module, StringBuilder path, int capacity);
}
