using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;

namespace TieU.Input;

// Only Win+V is special. RegisterHotKey remains the ordinary, hook-free path.
internal sealed class WinVShortcut : IDisposable
{
  private readonly Action pressed;
  private readonly HookProc callback;
  private readonly WinVGesture gesture = new();
  private readonly TaskCompletionSource<bool> ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private Dispatcher? pump;
  private volatile bool stopped;
  private readonly Thread thread;

  private WinVShortcut(Action onPress)
  {
    pressed = onPress;
    callback = Filter;
    thread = new Thread(Run) { IsBackground = true, Name = "TieU.WinV" };
  }

  internal static IDisposable? Start(Action onPress)
  {
    var listener = new WinVShortcut(onPress);
    listener.thread.Start();
    if (listener.ready.Task.Wait(1000) && listener.ready.Task.Result) return listener;
    listener.Dispose();
    return null;
  }

  private void Run()
  {
    IntPtr handle = IntPtr.Zero;
    try
    {
      // A busy WPF layout must never delay the system input queue.
      pump = Dispatcher.CurrentDispatcher;
      if (stopped) return;
      handle = SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, callback, GetModuleHandle(null), 0);
      if (handle == IntPtr.Zero) return;
      ready.TrySetResult(true);
      if (!stopped) Dispatcher.Run();
    }
    finally
    {
      if (handle != IntPtr.Zero) UnhookWindowsHookEx(handle);
      ready.TrySetResult(false);
      GC.KeepAlive(callback);
    }
  }

  private static bool Down(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;

  private IntPtr Filter(int code, IntPtr message, IntPtr data)
  {
    // Check just the virtual key. Never translate, record or forward typed content to the app.
    if (code == 0 && !stopped && Marshal.ReadInt32(data) == 'V')
    {
      int msg = message.ToInt32();
      if (msg is 0x100 or 0x101 or 0x104 or 0x105)
      {
        bool down = msg is 0x100 or 0x104;
        bool exact = down && WinVGesture.IsShortcut(Down(0x5b), Down(0x5c),
          Down(0x10), Down(0x11), Down(0x12), Down('V'));
        var action = gesture.Update(down, exact);
        if (action == WinVAction.Summon)
        {
          // Without another key between Win down/up, releasing Win opens Start.
          // This unassigned virtual key carries no text or modifier changes.
          Native.SendInput(2, Mask, Marshal.SizeOf<Native.Key>());
          pressed();
        }
        if (action != WinVAction.Pass) return new IntPtr(1);
      }
    }
    return CallNextHookEx(IntPtr.Zero, code, message, data);
  }

  public void Dispose()
  {
    if (stopped) return;
    stopped = true;
    pump?.BeginInvokeShutdown(DispatcherPriority.Send);
    thread.Join(250);
  }

  private static readonly Native.Key[] Mask = { new(0xe8), new(0xe8, true) };
  private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
  [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
  private static extern IntPtr GetModuleHandle(string? name);
  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern IntPtr SetWindowsHookEx(int kind, HookProc proc, IntPtr module, uint threadId);
  [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr handle);
  [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr handle, int code, IntPtr message, IntPtr data);
}

internal enum WinVAction { Pass, Summon, Suppress }

internal sealed class WinVGesture
{
  private bool captured;

  internal static bool IsShortcut(bool leftWin, bool rightWin, bool shift, bool control, bool alt, bool vHeld) =>
    (leftWin || rightWin) && !shift && !control && !alt && !vHeld;

  // Keep ownership of V until its matching release, including repeats after Win is released.
  internal WinVAction Update(bool down, bool exact)
  {
    if (captured)
    {
      if (!down) captured = false;
      return WinVAction.Suppress;
    }
    if (!down || !exact) return WinVAction.Pass;
    captured = true;
    return WinVAction.Summon;
  }
}
