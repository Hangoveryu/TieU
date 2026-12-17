using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace TieU.Input;

internal sealed class WindowsFocusSystem : IFocusSystem
{
  private const uint QueryProcess = 0x1000;
  private const uint UnexpectedGuiState = 0x02 | 0x04 | 0x08 | 0x10;
  private static readonly HashSet<string> UnsafeHosts = new(StringComparer.OrdinalIgnoreCase)
  {
    "cmd", "conhost", "OpenConsole", "WindowsTerminal", "WindowsTerminalPreview", "wt",
    "powershell", "powershell_ise", "pwsh", "wsl", "wslhost", "mintty", "putty", "kitty",
    "wezterm-gui", "wezterm", "alacritty", "ConEmu", "ConEmu64", "Cmder", "MobaXterm",
    "SecureCRT", "Xshell", "tabby", "Hyper", "Termius", "Warp", "WindowsConsoleHost",
    "mstsc", "msrdc", "vmconnect", "KeePass", "KeePassXC", "1Password", "Bitwarden"
  };
  private static readonly HashSet<string> NativeEdits = new(StringComparer.OrdinalIgnoreCase)
  {
    "RichEdit", "RichEdit20A", "RichEdit20W", "RichEdit50W", "RichEditD2D", "RichEditD2DPT"
  };

  private readonly uint self = Native.GetCurrentProcessId();
  private readonly int integrity = CurrentIntegrity();
  private readonly Func<IntPtr, bool> isVisible;

  internal WindowsFocusSystem() : this(Native.IsWindowVisible) { }

  // 非交互窗口站的桌面祖先不可见，隔离夹具只能以自己的 WS_VISIBLE 模拟该前提。
  internal WindowsFocusSystem(Func<IntPtr, bool> isVisible) => this.isVisible = isVisible;

  public long Now => (long)Native.GetTickCount64();
  public uint ClipboardSequence => Native.GetClipboardSequenceNumber();

  // A reader may have opened the clipboard with a null HWND. Looking at
  // GetOpenClipboardWindow alone cannot distinguish that from an idle clipboard.
  public bool ClipboardAvailable()
  {
    if (Native.GetOpenClipboardWindow() != IntPtr.Zero) return false;
    // Only use our existing writer HWND. Passing null again on Windows can
    // take over a null-HWND reader's lock and invalidate its CloseClipboard.
    var writer = Native.GetClipboardOwner();
    return writer != IntPtr.Zero && Native.GetWindowThreadProcessId(writer, out uint pid) != 0 &&
      pid == self && Native.OpenClipboard(writer) && Native.CloseClipboard();
  }
  public bool ModifiersHeld => Down(0x10) || Down(0x11) || Down(0x12) || Down(0x5b) || Down(0x5c) || Down(0x56);

  private static bool Down(int key) => (Native.GetAsyncKeyState(key) & 0x8000) != 0;

  public WindowIdentity? Capture() => Inspect(Native.GetForegroundWindow());

  // 在调用方显示面板前记录当前编辑控件。缺少任何程序身份依据时仍可返回定位信息。
  internal WindowIdentity? Inspect(IntPtr root)
  {
    if (root == IntPtr.Zero) return null;
    uint thread = Native.GetWindowThreadProcessId(root, out uint pid);
    if (thread == 0 || pid == 0 || pid == self) return null;

    long birth = 0;
    string name = string.Empty;
    bool available = false;
    using (var process = Native.OpenProcess(QueryProcess, false, pid))
    {
      if (!process.IsInvalid && Native.GetProcessTimes(process, out birth, out _, out _, out _))
      {
        name = ProcessName(process);
        int other = Integrity(process);
        available = birth > 0 && name.Length > 0 && other >= 0 && other <= integrity;
      }
    }

    var focus = IntPtr.Zero;
    Rectangle? anchor = null;
    bool caret = false;
    WindowIdentity Make(EditorKind kind, bool textOnly = false) =>
      new(root, focus, pid, thread, birth, name, kind, anchor, caret, textOnly);
    if (!Native.GuiInfo.Read(thread, out var gui) || gui.Active != root) return Make(EditorKind.None);
    focus = gui.Focus;
    if (gui.Caret != IntPtr.Zero && Belongs(gui.Caret, root, pid))
    {
      anchor = PanelPlacement.Caret(gui);
      if (anchor.HasValue && (!Native.GetWindowRect(root, out var area) || !area.Bounds.IntersectsWith(anchor.Value)))
        anchor = null;
      caret = anchor.HasValue;
    }
    if (!available || !Usable(root) || !Belongs(focus, root, pid) || !Usable(focus) ||
        (gui.Flags & UnexpectedGuiState) != 0) return Make(EditorKind.None);

    string kind = ClassOf(focus);
    string rootClass = ClassOf(root);
    if (IsExcluded(name, rootClass) || IsExcluded(name, kind)) return Make(EditorKind.None);
    if (!IsNativeEditor(kind))
    {
      bool chromium = IsChromiumSurface(rootClass) || IsChromiumSurface(kind);
      // Browsers already expose stable UIA identifiers for individual text fields.
      bool embedded = chromium && !name.Equals("chrome", StringComparison.OrdinalIgnoreCase) &&
        !name.Equals("msedge", StringComparison.OrdinalIgnoreCase);
      return new WindowIdentity(root, focus, pid, thread, birth, name, EditorKind.Automation, anchor, caret,
        chromium: chromium, embedded: embedded);
    }
    if (anchor == null && Native.GetWindowRect(focus, out var frame) && frame.Right > frame.Left && frame.Bottom > frame.Top)
      anchor = frame.Bounds;
    return Make(Writable(focus) ? EditorKind.NativeEdit : EditorKind.None, IsPlainEdit(kind));
  }

  public IDisposable? Watch(WindowIdentity window, Action revoke) => WindowWatch.Start(window, self, revoke);

  public ActiveWindow Foreground(WindowIdentity window)
  {
    IntPtr top = Native.GetForegroundWindow();
    if (top == IntPtr.Zero) return ActiveWindow.Other;
    if (top == window.Root) return ActiveWindow.Target;
    Native.GetWindowThreadProcessId(top, out uint pid);
    return pid == self ? ActiveWindow.Self : ActiveWindow.Other;
  }

  public bool Matches(WindowIdentity window, bool requireFocus)
  {
    if (window.Kind == EditorKind.None || window.Birth <= 0 || window.ProcessId == self ||
        !Usable(window.Root) || !Usable(window.Focus) ||
        Native.GetWindowThreadProcessId(window.Root, out uint pid) != window.ThreadId ||
        pid != window.ProcessId || !Belongs(window.Focus, window.Root, pid)) return false;
    using var process = Native.OpenProcess(QueryProcess, false, pid);
    if (process.IsInvalid || !Native.GetProcessTimes(process, out long birth, out _, out _, out _) ||
        birth != window.Birth) return false;

    if (window.Kind == EditorKind.NativeEdit &&
        (!IsNativeEditor(ClassOf(window.Focus)) || !Writable(window.Focus))) return false;
    var focus = ReadFocus(window);
    return focus == RestoredFocus.Exact || (!requireFocus && focus == RestoredFocus.Pending);
  }

  public RestoredFocus ReadFocus(WindowIdentity window)
  {
    if (!Native.GuiInfo.Read(window.ThreadId, out var gui) || (gui.Flags & UnexpectedGuiState) != 0)
      return RestoredFocus.Different;
    // 失去前台的输入线程可能暂时没有活动窗口。若已明确指向另一控件，则不能重新激活。
    if (gui.Active == window.Root && window.IsTransientRoot(gui.Focus)) return RestoredFocus.Pending;
    if ((gui.Active != IntPtr.Zero && gui.Active != window.Root) ||
        (gui.Focus != IntPtr.Zero && gui.Focus != window.Focus)) return RestoredFocus.Different;
    return gui.Active == window.Root && gui.Focus == window.Focus ? RestoredFocus.Exact : RestoredFocus.Pending;
  }

  public bool Activate(WindowIdentity window) =>
    Foreground(window) == ActiveWindow.Self && Usable(window.Root) && Native.SetForegroundWindow(window.Root);

  public PasteOutcome Send(WindowIdentity window, uint sequence, uint timeoutMs)
  {
    if (window.Denied) return PasteOutcome.Blocked;
    if (ReadFocus(window) != RestoredFocus.Exact || Foreground(window) != ActiveWindow.Target)
      return PasteOutcome.TargetChanged;
    if (ModifiersHeld) return PasteOutcome.ModifiersHeld;
    if (sequence == 0 || sequence != ClipboardSequence) return PasteOutcome.ClipboardChanged;
    if (window.Kind == EditorKind.NativeEdit)
      return DirectPaste(window.Focus, timeoutMs);
    if (window.Kind != EditorKind.Automation || IntPtr.Size != 8) return PasteOutcome.Blocked;

    // 一次排入完整组合。UIPI 限制、部分插入或不明结果均不重试。
    var keys = new[] { new Native.Key(0x11), new Native.Key(0x56), new Native.Key(0x56, true), new Native.Key(0x11, true) };
    return Native.SendInput(4, keys, Marshal.SizeOf<Native.Key>()) == 4 ? PasteOutcome.Sent : PasteOutcome.Unconfirmed;
  }

  internal static PasteOutcome DirectPaste(IntPtr editor, uint timeoutMs)
  {
    const uint paste = 0x0302;
    return Native.SendMessageTimeout(editor, paste, IntPtr.Zero, IntPtr.Zero, Native.SendFlags, timeoutMs, out _) != IntPtr.Zero
      ? PasteOutcome.Sent : PasteOutcome.Unconfirmed;
  }

  internal static bool IsPlainEdit(string name) =>
    name.Equals("Edit", StringComparison.OrdinalIgnoreCase) ||
    name.StartsWith("WindowsForms10.EDIT.", StringComparison.OrdinalIgnoreCase);

  internal static bool IsChromiumSurface(string name) =>
    name.StartsWith("Chrome_WidgetWin_", StringComparison.OrdinalIgnoreCase) ||
    name.Equals("Chrome_RenderWidgetHostHWND", StringComparison.OrdinalIgnoreCase);

  internal static bool IsNativeEditor(string name) =>
    NativeEdits.Contains(name) || IsPlainEdit(name) ||
    name.StartsWith("WindowsForms10.RichEdit50W.", StringComparison.OrdinalIgnoreCase) ||
    name.StartsWith("WindowsForms10.RichEdit20W.", StringComparison.OrdinalIgnoreCase);

  internal static bool IsExcluded(string process, string className)
  {
    if (string.IsNullOrWhiteSpace(process) || string.IsNullOrWhiteSpace(className) || UnsafeHosts.Contains(process))
      return true;
    return className.StartsWith("CASCADIA_", StringComparison.OrdinalIgnoreCase) ||
      className.StartsWith("VirtualConsole", StringComparison.OrdinalIgnoreCase) ||
      LooksLikeTerminal(className) ||
      className.Equals("ConsoleWindowClass", StringComparison.OrdinalIgnoreCase) ||
      className.Equals("PuTTY", StringComparison.OrdinalIgnoreCase) ||
      className.Equals("mintty", StringComparison.OrdinalIgnoreCase);
  }

  internal static bool LooksLikeTerminal(string name) =>
    name.IndexOf("xterm", StringComparison.OrdinalIgnoreCase) >= 0 ||
    name.IndexOf("terminal", StringComparison.OrdinalIgnoreCase) >= 0 ||
    name.IndexOf("TermControl", StringComparison.OrdinalIgnoreCase) >= 0 ||
    name.IndexOf("ConsoleWindow", StringComparison.OrdinalIgnoreCase) >= 0;

  private bool Usable(IntPtr hwnd) => hwnd != IntPtr.Zero && isVisible(hwnd) &&
    Native.IsWindowEnabled(hwnd) && !Native.IsIconic(hwnd);

  private static bool Belongs(IntPtr child, IntPtr root, uint pid) => child != IntPtr.Zero &&
    Native.GetWindowThreadProcessId(child, out uint owner) != 0 && owner == pid &&
    Native.GetAncestor(child, Native.ParentRoot) == root;

  private static bool Writable(IntPtr hwnd)
  {
    const long protectedStyles = 0x20 | 0x800; // ES_PASSWORD | ES_READONLY
    long style = Native.GetWindowLongPtr(hwnd, -16).ToInt64();
    if (style == 0 || (style & protectedStyles) != 0) return false;
    // EM_SETPASSWORDCHAR 不要求初始样式为 ES_PASSWORD，需同时检查掩码。
    return Native.SendMessageTimeout(hwnd, 0x00d2, IntPtr.Zero, IntPtr.Zero, Native.SendFlags, 12, out var mask)
      != IntPtr.Zero && mask == UIntPtr.Zero;
  }

  private static string ClassOf(IntPtr window)
  {
    var buffer = new StringBuilder(256);
    return Native.GetClassName(window, buffer, buffer.Capacity) > 0 ? buffer.ToString() : string.Empty;
  }

  private static string ProcessName(SafeFileHandle process)
  {
    int length = 2048;
    var path = new StringBuilder(length);
    if (!Native.QueryFullProcessImageName(process, 0, path, ref length)) return string.Empty;
    string value = path.ToString();
    string file = value.Substring(value.LastIndexOf('\\') + 1);
    return file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? file.Substring(0, file.Length - 4) : file;
  }

  private static int CurrentIntegrity()
  {
    using var process = Native.OpenProcess(QueryProcess, false, Native.GetCurrentProcessId());
    return process.IsInvalid ? -1 : Integrity(process);
  }

  private static int Integrity(SafeFileHandle process)
  {
    const int tokenIntegrityLevel = 25;
    if (!Native.OpenProcessToken(process, 0x8, out var token)) return -1;
    using (token)
    {
      Native.GetTokenInformation(token, tokenIntegrityLevel, IntPtr.Zero, 0, out int size);
      if (size < IntPtr.Size || size > 4096) return -1;
      IntPtr data = Marshal.AllocHGlobal(size);
      try
      {
        if (!Native.GetTokenInformation(token, tokenIntegrityLevel, data, size, out _)) return -1;
        IntPtr sid = Marshal.ReadIntPtr(data);
        if (sid == IntPtr.Zero) return -1;
        byte count = Marshal.ReadByte(Native.GetSidSubAuthorityCount(sid));
        return count == 0 ? -1 : Marshal.ReadInt32(Native.GetSidSubAuthority(sid, count - 1u));
      }
      finally { Marshal.FreeHGlobal(data); }
    }
  }
}
