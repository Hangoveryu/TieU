using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace TieU.Setup;

internal sealed partial class InstallAgent
{
  private const string ProgramName = "TieU.exe";
  private const string Uninstaller = "uninstall.exe";
  private const string Marker = ".tieu-install.sha256";
  private const string LinkName = "贴友 2.lnk";

  // 测试路径只存在于隔离编译物中。命令行和环境变量都不能切换安装身份。
#if INSTALL_LAB
  private const string UninstallKey = @"Software\TieU.InstallerLab\V2\Uninstall";
  private const string RunKey = @"Software\TieU.InstallerLab\V2\Run";
  private const string AppMutex = @"Local\TieU.InstallerLab.2";
  private static string LabRoot => Resource("labroot");
#else
  private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\{E9B33837-7AA0-4F14-A4FA-8286F349F134}";
  private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
  private const string AppMutex = @"Local\TieU.Desktop.2";
#endif

  private static string Resource(string name)
  {
    using var reader = new StreamReader(Assembly.GetExecutingAssembly().GetManifestResourceStream(name));
    return reader.ReadToEnd();
  }

  private static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

  private static bool Under(string path, string parent) =>
    path.StartsWith(parent.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);

  [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
  private static extern uint GetFileAttributesW(string path);

  [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true, CharSet = CharSet.Unicode)]
  private static extern uint QueryDosDeviceW(string drive, StringBuilder path, int count);

  // File.Exists 会把无权限、悬空连接等情况也报告为不存在。只有确实不存在时才允许新建。
  private static bool Exists(string path)
  {
    uint result = GetFileAttributesW(path);
    if (result == uint.MaxValue)
    {
      int error = Marshal.GetLastWin32Error();
      if (error == 2 || error == 3) return false;
      throw new Failure(21);
    }
    if ((result & (uint)FileAttributes.ReparsePoint) != 0) throw new Failure(21);
    return true;
  }

  private static void CheckAncestors(string directory, bool checkInstallations)
  {
    var directories = new Stack<DirectoryInfo>();
    for (var current = new DirectoryInfo(directory); current != null; current = current.Parent)
      directories.Push(current);
    foreach (var current in directories)
    {
      if (!Exists(current.FullName)) continue;
      if (!Directory.Exists(current.FullName)) throw new Failure(21);
      if (!checkInstallations) continue;
      foreach (string name in new[] { "portable.flag", "历史粘贴板.exe", "贴友.exe" })
      {
        if (Exists(Path.Combine(current.FullName, name))) throw new Failure(21);
      }
      if (!Same(current.FullName, directory) && Exists(Path.Combine(current.FullName, ProgramName)))
        throw new Failure(21);
    }
  }

  private static void RequireLocal(string directory)
  {
    if (!Regex.IsMatch(directory, @"^[a-zA-Z]:\\") || directory.Length < 4 ||
        directory.Length > 192 || !Same(directory, Path.GetFullPath(directory)))
      throw new Failure(21);

    foreach (string part in directory.Substring(3).Split('\\'))
    {
      if (part.Length == 0 || part.EndsWith(" ", StringComparison.Ordinal) ||
          part.EndsWith(".", StringComparison.Ordinal) || part.Contains("~") ||
          part.IndexOfAny(Path.GetInvalidFileNameChars()) != -1 ||
          Regex.IsMatch(part, @"^(CON|PRN|AUX|NUL|CONIN\$|CONOUT\$|COM[0-9¹²³]|LPT[0-9¹²³])\s*(\.|$)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
        throw new Failure(21);
    }
    var target = new StringBuilder(1024);
    if (new DriveInfo(directory.Substring(0, 3)).DriveType != DriveType.Fixed ||
        QueryDosDeviceW(directory.Substring(0, 2), target, target.Capacity) == 0 ||
        !target.ToString().StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase))
      throw new Failure(21);
  }

#if !INSTALL_LAB
  private static string Folder(Environment.SpecialFolder folder)
  {
    string path = Environment.GetFolderPath(folder, Environment.SpecialFolderOption.DoNotVerify);
    if (string.IsNullOrEmpty(path)) throw new Failure(21);
    return path;
  }
#endif

  private static void CheckTarget(string directory)
  {
    RequireLocal(directory);
#if INSTALL_LAB
    if (!Under(directory, Path.Combine(LabRoot, "Apps"))) throw new Failure(21);
#else
    string local = Folder(Environment.SpecialFolder.LocalApplicationData);
    string roaming = Folder(Environment.SpecialFolder.ApplicationData);
    string? legacyRoot = ReadString(@"Software\6aa5d7c7-573e-5e55-8a70-8d1f4d720941", "InstallLocation");
    foreach (string? path in new[]
    {
      legacyRoot, Path.Combine(local, "Programs", "history-clipboard"),
      Path.Combine(local, "TieU"), Path.Combine(roaming, "history-clipboard"),
      Path.Combine(roaming, "贴友"), Path.Combine(roaming, "历史粘贴板"),
      Folder(Environment.SpecialFolder.Windows), Folder(Environment.SpecialFolder.ProgramFiles),
      Folder(Environment.SpecialFolder.ProgramFilesX86)
    })
    {
      if (string.IsNullOrWhiteSpace(path)) continue;
      string protectedRoot = Path.GetFullPath(path!).TrimEnd('\\');
      if (Same(directory, protectedRoot) || Under(directory, protectedRoot) || Under(protectedRoot, directory))
        throw new Failure(21);
    }
#endif
    CheckAncestors(directory, true);
  }

  private static string Shortcut(bool desktop)
  {
#if INSTALL_LAB
    string folder = Path.Combine(LabRoot, desktop ? "Desktop" : "Programs");
#else
    string folder = Folder(desktop ? Environment.SpecialFolder.DesktopDirectory : Environment.SpecialFolder.Programs);
#endif
    RequireLocal(folder);
    CheckAncestors(folder, false);
    return Path.Combine(folder, LinkName);
  }
}
