using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;

namespace TieU.Setup;

// 直接使用 Shell 的 COM 接口，不启动脚本宿主，也不加载第三方已有的 .lnk。
internal static class ShellLink
{
  [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
  private class LinkObject { }

  // 保留 IShellLinkW 的原始方法顺序。未用方法仅占对应的接口槽位。
  [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
  private interface IShellLink
  {
    void GetPath();
    void GetIDList();
    void SetIDList();
    void GetDescription();
    void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
    void GetWorkingDirectory();
    void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
    void GetArguments();
    void SetArguments();
    void GetHotkey();
    void SetHotkey();
    void GetShowCmd();
    void SetShowCmd();
    void GetIconLocation();
    void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
    void SetRelativePath();
    void Resolve();
    void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
  }

  public static void Save(string linkFile, string executable)
  {
    var link = (IShellLink)new LinkObject();
    try
    {
      link.SetPath(executable);
      link.SetWorkingDirectory(Path.GetDirectoryName(executable));
      link.SetDescription("贴友 2");
      link.SetIconLocation(executable, 0);
      ((IPersistFile)link).Save(linkFile, false);
    }
    finally
    {
      Marshal.FinalReleaseComObject(link);
    }
  }
}
