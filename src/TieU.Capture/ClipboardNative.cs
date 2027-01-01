using System;
using System.Runtime.InteropServices;
using System.Text;

namespace TieU.Capture;

internal static class ClipboardNative
{
  internal const int UpdateMessage = 0x031D;
  internal const uint AnsiText = 1, OemText = 7, UnicodeText = 13, Locale = 16, Dib = 8, DibV5 = 17, Files = 15;
  internal static readonly uint Png = Format("PNG");
  internal static readonly uint PreferredDropEffect = Format("Preferred DropEffect");
  internal static readonly uint Ignore = Format("Clipboard Viewer Ignore");
  internal static readonly uint Exclude = Format("ExcludeClipboardContentFromMonitorProcessing");
  internal static readonly uint History = Format("CanIncludeInClipboardHistory");
  internal static readonly uint Cloud = Format("CanUploadToCloudClipboard");

  internal static uint Format(string name)
  {
    uint id = RegisterClipboardFormat(name);
    if (id == 0) throw new InvalidOperationException("系统暂时不能注册剪贴板格式");
    return id;
  }

  internal static string AppName(IntPtr window)
  {
    if (window == IntPtr.Zero) return string.Empty;
    GetWindowThreadProcessId(window, out uint pid);
    if (pid == 0) return string.Empty;
    var handle = OpenProcess(0x1000, false, pid);
    if (handle == IntPtr.Zero) return string.Empty;
    try
    {
      int length = 1024;
      var name = new StringBuilder(length);
      if (!QueryFullProcessImageName(handle, 0, name, ref length)) return string.Empty;
      var path = name.ToString();
      return CapturePolicy.NormalizeName(path.Substring(path.LastIndexOf('\\') + 1));
    }
    finally { CloseHandle(handle); }
  }

  [DllImport("user32.dll")] internal static extern bool AddClipboardFormatListener(IntPtr hwnd);
  [DllImport("user32.dll")] internal static extern bool RemoveClipboardFormatListener(IntPtr hwnd);
  [DllImport("user32.dll")] internal static extern bool OpenClipboard(IntPtr hwnd);
  [DllImport("user32.dll")] internal static extern bool EmptyClipboard();
  [DllImport("user32.dll")] internal static extern bool CloseClipboard();
  [DllImport("user32.dll")] internal static extern IntPtr GetClipboardData(uint format);
  [DllImport("user32.dll")] internal static extern IntPtr SetClipboardData(uint format, IntPtr memory);
  [DllImport("user32.dll")] internal static extern IntPtr GetClipboardOwner();
  [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
  [DllImport("user32.dll")] internal static extern uint GetClipboardSequenceNumber();
  [DllImport("user32.dll", SetLastError = true)] internal static extern uint EnumClipboardFormats(uint format);
  [DllImport("user32.dll")] internal static extern bool IsClipboardFormatAvailable(uint format);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
  [DllImport("user32.dll")] internal static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
  [DllImport("kernel32.dll")] internal static extern uint GetCurrentProcessId();
  [DllImport("kernel32.dll")] internal static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
  [DllImport("kernel32.dll")] internal static extern IntPtr GlobalLock(IntPtr memory);
  [DllImport("kernel32.dll")] internal static extern bool GlobalUnlock(IntPtr memory);
  [DllImport("kernel32.dll")] internal static extern UIntPtr GlobalSize(IntPtr memory);
  [DllImport("kernel32.dll")] internal static extern IntPtr GlobalFree(IntPtr memory);
  [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);
  [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
  private static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder path, ref int length);
}
