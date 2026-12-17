using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Threading;
using static TieU.Capture.ClipboardNative;

namespace TieU.Capture;

/// <summary>Explicit user actions only. A non-zero sequence is required for the paste step.</summary>
public static class ClipboardWriter
{
  private static readonly int[] Delays = { 10, 20, 40, 80, 120 };
  private static readonly Lazy<Task<HwndSource>> Host = new(StartThread);
  private static int _busy;
  public static uint CurrentSequence => GetClipboardSequenceNumber();

  public static async Task<IntPtr> GetOwnerAsync() => (await Host.Value).Handle;

  public static Task<uint> WriteTextAsync(IntPtr owner, string value, Func<bool> current,
    uint? expectedSequence = null, ClipboardRequest? request = null)
  {
    if (string.IsNullOrEmpty(value) || value.Length > ClipboardMonitor.MaxTextLength || value.IndexOf('\0') >= 0)
      throw new ArgumentException("文本为空或超出限制");
    return WriteAsync(owner, current, expectedSequence, request, blocks =>
      blocks.Add(new Block(UnicodeText, new UnicodeEncoding(false, false, true).GetBytes(value + '\0'))));
  }

  public static Task<uint> WriteImageAsync(IntPtr owner, byte[] bytes, Func<bool> current,
    uint? expectedSequence = null, ClipboardRequest? request = null) =>
    WriteAsync(owner, current, expectedSequence, request, blocks =>
    {
      var safe = ImageCodec.ForClipboard(bytes, out var pixels);
      blocks.Add(new Block(Png, safe));
      blocks.Add(new Block(Dib, BitmapInterop.Encode(pixels)));
    });

  // EmptyClipboard can synchronously call WM_DESTROYCLIPBOARD in a stalled external process.
  // Isolate that cost from both the WPF UI and the independent notification thread.
  private static Task<HwndSource> StartThread()
  {
    var ready = new TaskCompletionSource<HwndSource>(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
      try
      {
        using var host = new HwndSource(new HwndSourceParameters("TieU.ClipboardWriter.2")
        {
          ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 0, Height = 0
        });
        ready.TrySetResult(host);
        Dispatcher.Run();
      }
      catch (Exception error) { ready.TrySetException(error); }
    }) { IsBackground = true, Name = "TieU clipboard writer" };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    return ready.Task;
  }

  // 'current' authorizes replacement only before the commit. The caller independently
  // revalidates its target and the new sequence before sending any input.
  private static async Task<uint> WriteAsync(IntPtr owner, Func<bool> current, uint? expectedSequence,
    ClipboardRequest? request, Action<List<Block>> prepare)
  {
    uint before = GetClipboardSequenceNumber();
    IntPtr previousOwner = GetClipboardOwner();
    if (GetClipboardSequenceNumber() != before || (expectedSequence.HasValue && expectedSequence.Value != before))
      return 0;
    GetWindowThreadProcessId(owner, out uint pid);
    if (owner == IntPtr.Zero || pid != GetCurrentProcessId()) throw new ArgumentException("无效的应用窗口");
    if (request?.Active == false || !current() || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return 0;
    try
    {
      var host = await Host.Value;
      if (request?.Active == false || !current() || GetClipboardSequenceNumber() != before) return 0;
      var blocks = new List<Block>();
      try
      {
        await host.Dispatcher.InvokeAsync(() =>
        {
          if (request?.Active == false) return;
          var zero = new byte[4];
          blocks.Add(new Block(Exclude, zero));
          blocks.Add(new Block(History, zero));
          blocks.Add(new Block(Cloud, zero));
          blocks.Add(new Block(Ignore, zero));
          prepare(blocks);
        });
        if (request?.Active == false || !current() || GetClipboardSequenceNumber() != before) return 0;
        using var cancelled = new CancellationTokenSource();
        int committing = 0;
        var timer = Stopwatch.StartNew();
        var write = host.Dispatcher.InvokeAsync(() =>
        {
          for (int attempt = 0; ; ++attempt)
          {
            if (request?.Active == false || cancelled.IsCancellationRequested || GetClipboardSequenceNumber() != before ||
                timer.ElapsedMilliseconds >= 450) return 0u;
            if (OpenClipboard(host.Handle)) break;
            if (attempt >= Delays.Length) throw new InvalidOperationException("剪贴板正忙");
            Thread.Sleep(Delays[attempt]);
          }
          try
          {
            Interlocked.Exchange(ref committing, 1);
            // The UI may have cancelled after the last failed OpenClipboard.
            // Recheck under the lock without accessing WPF from this thread.
            if (GetClipboardOwner() != previousOwner || GetClipboardSequenceNumber() != before ||
                timer.ElapsedMilliseconds >= 450 || cancelled.IsCancellationRequested || request?.Active == false)
              return 0u;
            if (!EmptyClipboard()) throw new InvalidOperationException("无法写入剪贴板");
            // This operation is now irreversible. Complete the format group, even on a
            // late owner response. The caller must never paste after the deadline.
            foreach (var block in blocks) block.Transfer();
          }
          finally { CloseClipboard(); }
          uint sequence = GetClipboardSequenceNumber();
          return sequence != before && GetClipboardOwner() == host.Handle &&
            GetClipboardSequenceNumber() == sequence ? sequence : 0u;
        }).Task;
        while (!write.IsCompleted)
        {
          await Task.WhenAny(write, Task.Delay(16));
          if (!write.IsCompleted && Volatile.Read(ref committing) == 0)
          {
            try { if (!current()) cancelled.Cancel(); }
            catch { cancelled.Cancel(); await write; throw; }
          }
        }
        uint result = await write;
        return timer.ElapsedMilliseconds < 450 && !cancelled.IsCancellationRequested && request?.Active != false ? result : 0;
      }
      finally { foreach (var block in blocks) block.Dispose(); }
    }
    finally { Interlocked.Exchange(ref _busy, 0); }
  }

  private sealed class Block : IDisposable
  {
    private readonly uint _format;
    private IntPtr _memory;

    internal Block(uint format, byte[] bytes)
    {
      _format = format;
      _memory = GlobalAlloc(0x0042, (UIntPtr)(uint)bytes.Length);
      if (_memory == IntPtr.Zero) throw new OutOfMemoryException();
      try
      {
        var pointer = GlobalLock(_memory);
        if (pointer == IntPtr.Zero) throw new OutOfMemoryException();
        try { Marshal.Copy(bytes, 0, pointer, bytes.Length); }
        finally { GlobalUnlock(_memory); }
      }
      catch { Dispose(); throw; }
    }

    internal void Transfer()
    {
      if (SetClipboardData(_format, _memory) == IntPtr.Zero)
        throw new InvalidOperationException("系统拒绝写入剪贴板");
      _memory = IntPtr.Zero; // Windows owns successfully transferred handles.
    }

    public void Dispose()
    {
      if (_memory == IntPtr.Zero) return;
      GlobalFree(_memory);
      _memory = IntPtr.Zero;
    }
  }
}
