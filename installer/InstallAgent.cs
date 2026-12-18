using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using Microsoft.Win32;

namespace TieU.Setup;

// 仅解压到 NSIS 的临时目录，在同一进程内完成校验、替换和可撤销的系统集成。
internal sealed partial class InstallAgent
{
  private sealed class Failure(int code) : Exception
  {
    internal int Code { get; } = code;
  }

  private const string VersionText = "2.1.2";
  private const string RunName = "TieU";
  private static readonly string[] RegistrationNames =
  {
    "DisplayName", "Publisher", "DisplayVersion", "DisplayIcon", "InstallLocation",
    "UninstallString", "QuietUninstallString", "NoModify", "NoRepair", "EstimatedSize",
    "ManifestSHA256", "PreserveDirectory", "DesktopSHA256", "MenuSHA256"
  };
  private readonly string target;
  private readonly string scratch;
  private readonly string previous;
  private readonly string next;
  private readonly Dictionary<string, string> payload;
  private readonly Stack<Action> rollback = new();
  private readonly Dictionary<string, string> cleanup = new();
  private readonly Dictionary<string, (object Value, RegistryValueKind Kind)> registration = new();
  private string Executable => Path.Combine(target, ProgramName);
  private string Command => "\"" + Path.Combine(target, Uninstaller) + "\"";

  private InstallAgent(string directory)
  {
    target = directory;
    scratch = Path.Combine(Path.GetDirectoryName(directory), ".tieu-" + Guid.NewGuid().ToString("N"));
    previous = Path.Combine(scratch, "old");
    next = Path.Combine(scratch, "new");
    payload = Parse(Resource("payload"));
  }

  [STAThread]
  private static int Main(string[] args)
  {
    try
    {
      if (args.Length != 2 || (args[0] != "install" && args[0] != "uninstall") ||
          !args[1].StartsWith("@", StringComparison.Ordinal) || !args[1].EndsWith("#", StringComparison.Ordinal))
        return 21;
      using var mutex = new Mutex(false, AppMutex, out bool created);
      if (!created) return 20;
      string root = args[1].Substring(1, args[1].Length - 2).TrimEnd('\\');
      CheckTarget(root);
      var agent = new InstallAgent(root);
      agent.Apply(args[0] == "uninstall");
      return 0;
    }
    catch (Failure failure) { return failure.Code; }
    catch { return 26; }
  }

  private static string Hash(string path)
  {
    using var sha = SHA256.Create();
    using var file = File.OpenRead(path);
    return BitConverter.ToString(sha.ComputeHash(file)).Replace("-", "");
  }

  private static bool Matches(string path, string digest) =>
    Exists(path) && File.Exists(path) && new FileInfo(path).Length <= 32 * 1024 * 1024 && Hash(path) == digest;

  private static Dictionary<string, string> Parse(string text)
  {
    var files = new Dictionary<string, string>(StringComparer.Ordinal);
    using var input = new StringReader(text);
    string? line;
    while ((line = input.ReadLine()) != null)
    {
      string[] pair = line.Split('\t');
      if (pair.Length != 2 || !Regex.IsMatch(pair[1], "^[0-9A-F]{64}$") ||
          !Regex.IsMatch(pair[0], @"^[a-zA-Z0-9\u4E00-\u9FFF][a-zA-Z0-9\u4E00-\u9FFF.]*$") ||
          files.ContainsKey(pair[0])) throw new Failure(24);
      files.Add(pair[0], pair[1]);
    }
    if (!files.ContainsKey(ProgramName)) throw new Failure(24);
    return files;
  }

  private static string? ReadString(string key, string name)
  {
    using var handle = Registry.CurrentUser.OpenSubKey(key);
    if (handle?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not string value ||
        handle.GetValueKind(name) != RegistryValueKind.String) return null;
    return value;
  }

  // 按值回滚，不覆盖安装期间由其他程序改写的项，也不删除其他值或子键。
  private void ChangeValue(string key, string name, object? value, string? requireExact = null)
  {
    using var handle = Registry.CurrentUser.OpenSubKey(key, true) ??
      (value == null ? null : Registry.CurrentUser.CreateSubKey(key));
    if (handle == null) return;
    object? before = handle.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    RegistryValueKind oldKind = before == null ? RegistryValueKind.None : handle.GetValueKind(name);
    if (key == UninstallKey)
    {
      // Changes by another process between preflight and commit must not be lost.
      if (registration.TryGetValue(name, out var saved)
        ? saved.Kind != oldKind || !Equals(saved.Value, before)
        : before != null) throw new Failure(23);
    }
    var kind = value == null ? RegistryValueKind.None :
      value is int ? RegistryValueKind.DWord : RegistryValueKind.String;
    if (Equals(before, value) && oldKind == kind) return;
    if (requireExact != null && (oldKind != RegistryValueKind.String || !Equals(before, requireExact))) return;
    if (value == null) handle.DeleteValue(name);
    else handle.SetValue(name, value, kind);
    rollback.Push(() =>
    {
      using var restore = Registry.CurrentUser.OpenSubKey(key, true);
      if (restore == null || !Equals(restore.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames), value) ||
          (value != null && restore.GetValueKind(name) != kind))
        throw new Failure(27);
      if (before == null) restore.DeleteValue(name, false);
      else restore.SetValue(name, before, oldKind);
    });
  }

  private static void RemoveEmptyRegistration()
  {
    using (var key = Registry.CurrentUser.OpenSubKey(UninstallKey))
      if (key == null || key.ValueCount != 0 || key.SubKeyCount != 0) return;
    Registry.CurrentUser.DeleteSubKey(UninstallKey, false);
  }

  private Dictionary<string, string>? ExistingInstall(bool uninstall, out bool preserve)
  {
    preserve = Directory.Exists(target);
    using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
    if (key == null)
    {
      if (uninstall) throw new Failure(23);
      if (preserve && Directory.EnumerateFileSystemEntries(target).Any()) throw new Failure(22);
      return null;
    }

    if (!Same(ReadString(UninstallKey, "InstallLocation") ?? "", target) ||
        !Same(ReadString(UninstallKey, "UninstallString") ?? "", Command) ||
        !Version.TryParse(ReadString(UninstallKey, "DisplayVersion"), out var prior) || prior.Major != 2)
      throw new Failure(23);
    if (prior > Version.Parse(VersionText)) throw new Failure(25);
    foreach (string name in RegistrationNames)
    {
      if (key.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is not { } value) continue;
      var kind = key.GetValueKind(name);
      var expected = name is "NoModify" or "NoRepair" or "EstimatedSize" or "PreserveDirectory"
        ? RegistryValueKind.DWord : RegistryValueKind.String;
      if (kind != expected) throw new Failure(23);
      registration.Add(name, (value, kind));
    }
    preserve = !Equals(key.GetValue("PreserveDirectory"), 0);
    string marker = Path.Combine(target, Marker);
    string checksum = ReadString(UninstallKey, "ManifestSHA256") ?? "";
    if (!Matches(marker, checksum) || new FileInfo(marker).Length > 16 * 1024) throw new Failure(24);
    var records = Parse(File.ReadAllText(marker));
    if (!records.ContainsKey(Uninstaller) ||
        records.Keys.Any(name => name != Uninstaller && name != "快速上手.txt" && !payload.ContainsKey(name)))
      throw new Failure(24);
    records.Add(Marker, checksum);

    if (!uninstall && Directory.EnumerateFileSystemEntries(target).Any(path => !records.ContainsKey(Path.GetFileName(path))))
      throw new Failure(22);
    foreach (var record in records.ToList())
    {
      string path = Path.Combine(target, record.Key);
      if (!Matches(path, record.Value))
      {
        if (!uninstall) throw new Failure(24);
        // 卸载时留下缺失或已被换掉的文件，尤其不能拿清单里的名字当作归属证明。
        records.Remove(record.Key);
        continue;
      }
      try { using var check = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None); }
      catch (IOException) { throw new Failure(20); }
    }
    return records;
  }

  private string Stage()
  {
    string source = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "payload");
    CheckAncestors(source, false);
    Directory.CreateDirectory(next);
    string uninstaller = Path.Combine(source, Uninstaller);
    if (!Exists(uninstaller) || new FileInfo(uninstaller).Length == 0) throw new Failure(24);
    payload.Add(Uninstaller, Hash(uninstaller));
    foreach (var record in payload)
    {
      string from = Path.Combine(source, record.Key);
      string to = Path.Combine(next, record.Key);
      if (!Exists(from)) throw new Failure(24);
      File.Copy(from, to);
      cleanup.Add(to, record.Value);
      if (!Matches(to, record.Value)) throw new Failure(24);
    }
    string marker = Path.Combine(next, Marker);
    using (var stream = new FileStream(marker, FileMode.CreateNew, FileAccess.Write))
    using (var writer = new StreamWriter(stream, new UTF8Encoding(false)))
      foreach (var record in payload) writer.WriteLine(record.Key + "\t" + record.Value);
    string digest = Hash(marker);
    cleanup.Add(marker, digest);
    return digest;
  }

  private void Register(string digest, bool preserve)
  {
    long bytes = Directory.GetFiles(target).Sum(path => new FileInfo(path).Length);
    ChangeValue(UninstallKey, "InstallLocation", target);
    ChangeValue(UninstallKey, "UninstallString", Command);
    ChangeValue(UninstallKey, "QuietUninstallString", Command + " /S");
    ChangeValue(UninstallKey, "DisplayVersion", VersionText);
    ChangeValue(UninstallKey, "Publisher", "TieU");
    ChangeValue(UninstallKey, "DisplayIcon", "\"" + Executable + "\",0");
    ChangeValue(UninstallKey, "EstimatedSize", checked((int)((bytes + 1023) / 1024)));
    ChangeValue(UninstallKey, "NoModify", 1);
    ChangeValue(UninstallKey, "NoRepair", 1);
    ChangeValue(UninstallKey, "ManifestSHA256", digest);
    ChangeValue(UninstallKey, "PreserveDirectory", preserve ? 1 : 0);
    ChangeValue(UninstallKey, "DisplayName", "贴友 2");
  }

  private void CreateLink(bool desktop)
  {
    string name = desktop ? "DesktopSHA256" : "MenuSHA256";
    string link;
    try
    {
      link = Shortcut(desktop);
      if (Exists(link)) return;
      Directory.CreateDirectory(Path.GetDirectoryName(link));
    }
    catch (Failure) { return; }  // 重定向到远程或重解析目录时不创建快捷方式。
    string temp = Path.Combine(scratch, name + ".lnk");
    ShellLink.Save(temp, Executable);
    string hash = Hash(temp);
    cleanup.Add(temp, hash);
    File.Copy(temp, link);
    rollback.Push(() => { if (Matches(link, hash)) File.Delete(link); });
    ChangeValue(UninstallKey, name, hash);
  }

  private void SaveFile(string file, string backup, string digest)
  {
    if (!Matches(file, digest)) throw new Failure(24);
    File.Move(file, backup);
    rollback.Push(() => File.Move(backup, file));
    cleanup.Add(backup, digest);
  }

  private void RemoveLink(bool desktop)
  {
    string name = desktop ? "DesktopSHA256" : "MenuSHA256";
    string? expected = ReadString(UninstallKey, name);
    if (expected == null) return;
    string link;
    try { link = Shortcut(desktop); }
    catch (Failure) { return; }
    if (Matches(link, expected)) SaveFile(link, Path.Combine(scratch, name + ".lnk"), expected);
  }

  private void Uninstall(Dictionary<string, string> files)
  {
    Directory.CreateDirectory(previous);
    foreach (var file in files)
      SaveFile(Path.Combine(target, file.Key), Path.Combine(previous, file.Key), file.Value);
    RemoveLink(true);
    RemoveLink(false);
    string autostart = "\"" + Executable + "\" --autostart";
    if (ReadString(RunKey, RunName) == autostart)
      ChangeValue(RunKey, RunName, null, autostart);
    foreach (string name in RegistrationNames) ChangeValue(UninstallKey, name, null);
    RemoveEmptyRegistration();
  }

  private void Install(Dictionary<string, string>? files, bool preserve)
  {
    string digest = Stage();
    CheckTarget(target);
    if (preserve)
    {
      // 如果用户先建了空目录，保留原目录权限，在同卷逐件替换文件。
      Directory.CreateDirectory(previous);
      if (files != null)
        foreach (var file in files)
          SaveFile(Path.Combine(target, file.Key), Path.Combine(previous, file.Key), file.Value);
      if (Directory.EnumerateFileSystemEntries(target).Any()) throw new Failure(22);
      foreach (string name in payload.Keys.Concat(new[] { Marker }))
      {
        string staged = Path.Combine(next, name);
        string installed = Path.Combine(target, name);
        File.Move(staged, installed);
        rollback.Push(() => File.Move(installed, staged));
      }
    }
    else
    {
      if (files != null)
      {
        Directory.Move(target, previous);
        rollback.Push(() => Directory.Move(previous, target));
        foreach (var file in files)
        {
          string oldFile = Path.Combine(previous, file.Key);
          if (!Matches(oldFile, file.Value)) throw new Failure(24);
          cleanup.Add(oldFile, file.Value);
        }
        if (Directory.EnumerateFileSystemEntries(previous).Any(p => !files.ContainsKey(Path.GetFileName(p))))
          throw new Failure(22);
      }
      Directory.Move(next, target);
      rollback.Push(() => Directory.Move(target, next));
    }
    Register(digest, preserve);
    if (files == null)
    {
      CreateLink(false);
      CreateLink(true);
    }
#if INSTALL_LAB
    // 只在隔离包里模拟最后一步失败，让升级回退可以稳定复测。
    if (Exists(Path.Combine(LabRoot, "fail-after-register.flag"))) throw new Failure(26);
#endif
  }

  private static void TryDeleteEmpty(string directory)
  {
    try { if (Exists(directory)) Directory.Delete(directory, false); }
    catch { } // 非空或受保护的目录始终保留。
  }

  private void Apply(bool uninstall)
  {
    var owned = ExistingInstall(uninstall, out bool preserve);
    if (Exists(scratch)) throw new Failure(21);
    Directory.CreateDirectory(scratch);
    CheckAncestors(scratch, false);
    bool retainBackup = false;
    try
    {
      if (uninstall) Uninstall(owned!);
      else Install(owned, preserve);
      rollback.Clear();
      if (uninstall && !preserve) TryDeleteEmpty(target);
    }
    catch
    {
      while (rollback.Count != 0)
      {
        try { rollback.Pop()(); }
        catch { retainBackup = true; }
      }
      if (owned == null)
      {
        try { RemoveEmptyRegistration(); }
        catch { retainBackup = true; }
      }
      if (retainBackup) throw new Failure(27);
      throw;
    }
    finally
    {
      if (!retainBackup)
      {
        foreach (var file in cleanup)
        {
          try
          {
            CheckAncestors(Path.GetDirectoryName(file.Key), false);
            if (Matches(file.Key, file.Value)) File.Delete(file.Key);
          }
          catch { } // 不对清单之外、已改变或已被占用的文件做强制删除。
        }
        TryDeleteEmpty(previous);
        TryDeleteEmpty(next);
        TryDeleteEmpty(scratch);
      }
    }
  }
}
