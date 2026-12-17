using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows.Interop;
using System.Windows.Threading;

namespace TieU.Input;

public sealed class GlobalHotKey : IDisposable
{
  private const int HotKeyMessage = 0x0312;
  private readonly HwndSource source;
  private readonly Dispatcher dispatcher;
  private readonly HotKeyBinding binding;
  private readonly Func<Action, IDisposable?> installWinV;
  private IDisposable? winV;
  private int generation;
  private bool disposed;

  public event Action? Pressed;
  public string? Current => winV != null ? "Win+V" : binding.Current;
  public bool WinVActive => winV != null;

  public GlobalHotKey() : this(null) { }

  internal IntPtr Handle => source.Handle;

  internal GlobalHotKey(HotKeyBinding? bindingOverride, Func<Action, IDisposable?>? install = null)
  {
    installWinV = install ?? WinVShortcut.Start;
    dispatcher = Dispatcher.CurrentDispatcher;
    source = new HwndSource(new HwndSourceParameters("TieU.HotKey", 0, 0)
    {
      ParentWindow = new IntPtr(-3), // HWND_MESSAGE
      WindowStyle = 0
    });
    binding = bindingOverride ?? new HotKeyBinding(Register, id => UnregisterHotKey(source.Handle, id));
    source.AddHook(WindowMessage);
  }

  public static bool TryNormalize(string value, out string normalized) =>
    HotKeyBinding.TryParse(value, out normalized, out _);

  public bool TryRegister(string shortcut, out string error)
  {
    dispatcher.VerifyAccess();
    if (disposed)
    {
      error = "快捷键服务已关闭";
      return false;
    }
    if (WinVActive)
    {
      error = "请先关闭 Win+V 接管";
      return false;
    }
    return binding.Change(shortcut, out error);
  }

  public bool EnableWinV(out string error)
  {
    dispatcher.VerifyAccess();
    error = "";
    if (disposed) { error = "快捷键服务已关闭"; return false; }
    if (WinVActive) return true;
    int id = ++generation;
    var listener = installWinV(() =>
    {
      ulong tick = Native.GetTickCount64();
      var original = Native.GetForegroundWindow();
      dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
      {
        if (!disposed && generation == id && WinVActive && Native.GetTickCount64() - tick < 1000 &&
            original == Native.GetForegroundWindow()) Pressed?.Invoke();
      }));
    });
    if (listener == null)
    {
      error = "无法接管 Win+V，请检查系统限制或其他快捷键工具";
      return false;
    }
    if (!binding.Deactivate())
    {
      listener.Dispose();
      error = "未能释放原快捷键，已取消 Win+V 接管";
      return false;
    }
    winV = listener;
    return true;
  }

  public void DisableWinV()
  {
    dispatcher.VerifyAccess();
    ++generation;
    var listener = winV;
    winV = null;
    listener?.Dispose();
  }

  private int Register(int id, uint chord)
  {
    const uint noRepeat = 0x4000;
    if (RegisterHotKey(source.Handle, id, (chord & 0xffff) | noRepeat, chord >> 16)) return 0;
    int error = Marshal.GetLastWin32Error();
    return error == 0 ? -1 : error;
  }

  private IntPtr WindowMessage(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
  {
    if (!disposed && message == HotKeyMessage && binding.Matches(wParam.ToInt64(), lParam.ToInt64()))
    {
      handled = true;
      Pressed?.Invoke();
    }
    return IntPtr.Zero;
  }

  public void Dispose()
  {
    dispatcher.VerifyAccess();
    if (disposed) return;
    disposed = true;
    DisableWinV();
    binding.Release();
    source.RemoveHook(WindowMessage);
    source.Dispose();
    Pressed = null;
  }

  [DllImport("user32.dll", SetLastError = true)]
  private static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);

  [DllImport("user32.dll")]
  private static extern bool UnregisterHotKey(IntPtr hwnd, int id);
}

internal sealed class HotKeyBinding(Func<int, uint, int> acquire, Func<int, bool> release)
{
  private const uint Alt = 1, Ctrl = 2, Shift = 4;
  private const string Invalid = "请使用不影响输入的组合，例如 Alt+C、Ctrl+Alt+K 或 F8。复制、粘贴和常用系统键已保留";
  private readonly HashSet<int> reserved = new();
  private int nextId;
  private int active;
  private uint chord;

  internal string? Current { get; private set; }

  internal static bool TryParse(string? shortcut, out string normalized, out uint chord)
  {
    normalized = string.Empty;
    chord = 0;
    if (string.IsNullOrWhiteSpace(shortcut) || shortcut!.Length > 64) return false;
    foreach (char c in shortcut)
      if (c < ' ' || c > '~') return false;
    string[] parts = shortcut.Split('+');
    if (parts.Length > 4) return false;
    uint modifiers = 0;
    for (int i = 0; i < parts.Length - 1; i++)
    {
      uint flag = parts[i].Trim().ToUpperInvariant() switch
      {
        "CTRL" or "CONTROL" => Ctrl,
        "SHIFT" => Shift,
        "ALT" => Alt,
        _ => 0
      };
      if (flag == 0 || (modifiers & flag) != 0) return false;
      modifiers |= flag;
    }

    string key = parts[parts.Length - 1].Trim().ToUpperInvariant();
    uint vk;
    if (key.Length == 1 && key[0] is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
    {
      // Shift+字母/数字会拦截普通输入，Alt+数字留给面板快选。
      if ((modifiers & (Ctrl | Alt)) == 0 || (modifiers == Alt && key[0] <= '9')) return false;
      if ((modifiers == Ctrl || modifiers == (Ctrl | Shift)) && key is "C" or "V" or "X") return false;
      if (modifiers == (Ctrl | Alt) && key == "V") return false;
      if (modifiers == Ctrl && key is "A" or "Z" or "Y" or "F" or "S" or "P" or "M" or "0" or "1") return false;
      vk = key[0];
    }
    else if (key.Length is 2 or 3 && key[0] == 'F' && key[1] != '0' &&
      uint.TryParse(key.Substring(1), NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
      number is >= 1 and <= 24 and not 12)
    {
      if (modifiers == Alt && number == 4 || modifiers == 0 && number is 1 or 2 or 5 ||
          modifiers == Shift && number == 10) return false;
      vk = 0x70u + number - 1;
    }
    else return false;

    normalized = ((modifiers & Ctrl) != 0 ? "Ctrl+" : "") +
      ((modifiers & Alt) != 0 ? "Alt+" : "") +
      ((modifiers & Shift) != 0 ? "Shift+" : "") + key;
    chord = (vk << 16) | modifiers;
    return true;
  }

  internal bool Change(string shortcut, out string error)
  {
    error = string.Empty;
    if (!TryParse(shortcut, out string name, out uint requested))
    {
      error = Invalid;
      return false;
    }
    if (active != 0 && requested == chord) return true;
    if (reserved.Count >= 0xbfff)
    {
      error = "快捷键资源不足，请重启贴友后重试";
      return false;
    }

    // 先占用新键。注册失败时旧键始终可用，未生效的消息不会触发唤起。
    do { nextId = nextId % 0xbfff + 1; } while (reserved.Contains(nextId));
    int candidate = nextId;
    int result = acquire(candidate, requested);
    if (result != 0)
    {
      error = result == 1409 ? "该快捷键已被占用，请尝试其他组合" : "系统未能注册快捷键，请换一个组合或稍后重试";
      return false;
    }
    reserved.Add(candidate);
    if (active != 0 && !release(active))
    {
      if (release(candidate)) reserved.Remove(candidate);
      error = "原快捷键无法释放，已保留原设置。请重启贴友后重试";
      return false;
    }
    reserved.Remove(active);
    active = candidate;
    chord = requested;
    Current = name;
    return true;
  }

  internal bool Matches(long id, long combination) => active != 0 && id == active &&
    (unchecked((uint)combination) & ~0x4000u) == chord;

  internal bool Deactivate()
  {
    if (active != 0 && !release(active)) return false;
    reserved.Remove(active);
    active = 0;
    Current = null;
    return true;
  }

  internal void Release()
  {
    active = 0;
    Current = null;
    foreach (int id in reserved) release(id);
    reserved.Clear();
  }
}
