using System;

namespace TieU.Input;

// 只在目标有效期内订阅。即使用户离开后又切回贴友，也能发现中间的前台变化。
internal sealed class WindowWatch : IDisposable
{
  private const uint Foreground = 0x0003, Destroy = 0x8001, Focus = 0x8005;
  private readonly WindowIdentity target;
  private readonly uint self;
  private readonly Action revoke;
  private readonly Native.WinEvent callback;
  private IntPtr foreground, destroy, focus;
  private bool disposed;

  private WindowWatch(WindowIdentity target, uint self, Action revoke)
  {
    this.target = target;
    this.self = self;
    this.revoke = revoke;
    callback = Changed;
  }

  internal static WindowWatch? Start(WindowIdentity window, uint self, Action revoke)
  {
    var watch = new WindowWatch(window, self, revoke);
    watch.foreground = watch.Subscribe(Foreground, 0);
    watch.destroy = watch.Subscribe(Destroy, window.ProcessId);
    watch.focus = watch.Subscribe(Focus, window.ProcessId);
    if (watch.foreground != IntPtr.Zero && watch.destroy != IntPtr.Zero && watch.focus != IntPtr.Zero) return watch;
    watch.Dispose();
    return null;
  }

  private IntPtr Subscribe(uint eventId, uint pid)
  {
    const uint outOfContextSkipOwnProcess = 2;
    return Native.SetWinEventHook(eventId, eventId, IntPtr.Zero, callback, pid, 0, outOfContextSkipOwnProcess);
  }

  private void Changed(IntPtr hook, uint eventId, IntPtr hwnd, int obj, int child, uint origin, uint time)
  {
    if (disposed) return;
    if (eventId == Foreground && hwnd != target.Root)
    {
      Native.GetWindowThreadProcessId(hwnd, out uint pid);
      if (pid != self) revoke();
    }
    else if (eventId == Destroy && obj == 0 && child == 0 && (hwnd == target.Root || hwnd == target.Focus))
    {
      revoke();
    }
    else if (eventId == Focus && hwnd != target.Focus && Native.GetForegroundWindow() == target.Root)
    {
      if (!Native.GuiInfo.Read(target.ThreadId, out var gui) ||
          (gui.Focus != IntPtr.Zero && gui.Focus != target.Focus && !target.IsTransientRoot(gui.Focus))) revoke();
    }
  }

  public void Dispose()
  {
    if (disposed) return;
    disposed = true;
    if (foreground != IntPtr.Zero) Native.UnhookWinEvent(foreground);
    if (destroy != IntPtr.Zero) Native.UnhookWinEvent(destroy);
    if (focus != IntPtr.Zero) Native.UnhookWinEvent(focus);
    GC.KeepAlive(callback);
  }
}
