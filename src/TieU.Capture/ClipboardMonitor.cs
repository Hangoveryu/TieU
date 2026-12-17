using System;
using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Threading;
using static TieU.Capture.ClipboardNative;

namespace TieU.Capture;

public enum CaptureIssue { ClipboardBusy, TooLarge, BadFormat, Overloaded, SaveFailed, ListenerFailed }

public sealed class CapturedItem
{
  public string? Text { get; }
  public ClipImage? Image { get; }
  public string Source { get; }
  public long CreatedAt { get; }

  internal CapturedItem(string? text, ClipImage? image, string source, long timestamp)
  {
    Text = text;
    Image = image;
    Source = source;
    CreatedAt = timestamp;
  }
}

/// <summary>
/// Clipboard notifications run on their own STA. Delayed rendering by an external owner can
/// stall GetClipboardData. Never make the UI wait for that call or do WIC/SQLite work in it.
/// </summary>
public sealed class ClipboardMonitor : IDisposable
{
  public const int MaxTextLength = 1_048_576;
  private const int BufferLimit = 80 * 1024 * 1024;
  private static readonly int[] Retries = { 12, 24, 48, 96, 160, 240 };
  private readonly BlockingCollection<Packet> _packets = new(32);
  private readonly Func<CapturedItem, Task> _onItem;
  private readonly Action<CaptureIssue> _onIssue;
  private volatile CapturePolicy _policy;
  private volatile Dispatcher? _dispatcher;
  private volatile bool _stopped;
  private int _started;
  private int _bytes;
  private IntPtr _window;
  private uint _seen;
  private volatile uint _policyBarrier;
  private DispatcherTimer? _retry;
  private bool _posted;
  private readonly TaskCompletionSource<bool> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

  public ClipboardMonitor(CapturePolicy policy, Func<CapturedItem, Task> onItem, Action<CaptureIssue> onIssue)
  {
    _policy = policy;
    _onItem = onItem;
    _onIssue = onIssue;
  }

  public Task StartAsync()
  {
    if (_stopped) throw new ObjectDisposedException(nameof(ClipboardMonitor));
    if (Interlocked.Exchange(ref _started, 1) == 0)
    {
      StartSta(Consume, "TieU image processing");
      StartSta(Listen, "TieU clipboard messages");
    }
    return _ready.Task;
  }

  private static void StartSta(ThreadStart work, string name)
  {
    var thread = new Thread(work) { IsBackground = true, Name = name };
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
  }

  public void Configure(CapturePolicy policy)
  {
    if (policy == null) throw new ArgumentNullException(nameof(policy));
    // A queued Windows notification may belong to the previous (paused) session.
    _policyBarrier = GetClipboardSequenceNumber();
    _policy = policy;
  }

  private void Listen()
  {
    try
    {
      var dispatcher = Dispatcher.CurrentDispatcher;
      _dispatcher = dispatcher;
      if (_stopped) { _ready.TrySetCanceled(); return; }
      using var host = new HwndSource(new HwndSourceParameters("TieU.Clipboard")
      {
        ParentWindow = new IntPtr(-3), WindowStyle = 0, Width = 0, Height = 0
      });
      _window = host.Handle;
      host.AddHook(Messages);
      _seen = GetClipboardSequenceNumber();
      if (!AddClipboardFormatListener(_window))
        throw new InvalidOperationException("无法接收系统剪贴板通知");
      _ready.TrySetResult(true);
      try { Dispatcher.Run(); }
      finally
      {
        _retry?.Stop();
        RemoveClipboardFormatListener(_window);
        host.RemoveHook(Messages);
      }
    }
    catch (Exception e)
    {
      if (!_ready.TrySetException(e) && !_stopped) Report(CaptureIssue.ListenerFailed);
    }
    finally
    {
      _dispatcher = null;
      _packets.CompleteAdding();
    }
  }

  private IntPtr Messages(IntPtr hwnd, int message, IntPtr w, IntPtr l, ref bool handled)
  {
    if (message == UpdateMessage && !_posted && !_stopped)
    {
      _posted = true;
      _dispatcher!.BeginInvoke(DispatcherPriority.Send, new Action(() =>
      {
        _posted = false;
        uint sequence = GetClipboardSequenceNumber();
        if (_stopped || sequence == _seen) return;
        _retry?.Stop();
        _seen = sequence;
        var policy = _policy;
        if (!policy.Paused && sequence != _policyBarrier)
          Read(sequence, policy, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 0);
      }));
    }
    return IntPtr.Zero;
  }

  private void Read(uint version, CapturePolicy policy, long timestamp, int attempt)
  {
    if (_stopped || policy != _policy || version != GetClipboardSequenceNumber()) return;
    if (!OpenClipboard(_window))
    {
      if (attempt == Retries.Length) { Report(CaptureIssue.ClipboardBusy); return; }
      _retry?.Stop();
      _retry = new DispatcherTimer(TimeSpan.FromMilliseconds(Retries[attempt]), DispatcherPriority.Normal,
        (sender, _) =>
        {
          ((DispatcherTimer)sender!).Stop();
          Read(version, policy, timestamp, attempt + 1);
        }, _dispatcher!);
      return;
    }

    try
    {
      if (version != GetClipboardSequenceNumber() || IgnoreByFormat()) return;
      IntPtr owner = GetClipboardOwner();
      if (owner != IntPtr.Zero)
      {
        GetWindowThreadProcessId(owner, out uint pid);
        if (pid == GetCurrentProcessId()) return;
      }
      string source = AppName(owner);
      string foreground = AppName(GetForegroundWindow());
      if (policy.Blocks(source, foreground)) return;
      if (source.Length == 0) source = foreground;
      if (!policy.RememberSource) source = string.Empty;

      uint format;
      int limit;
      if (IsClipboardFormatAvailable(Png))
      {
        if (!policy.CaptureImages) return;
        format = Png;
        limit = ImageCodec.MaxPng;
      }
      else if (IsClipboardFormatAvailable(Dib) || IsClipboardFormatAvailable(DibV5))
      {
        if (!policy.CaptureImages) return;
        format = IsClipboardFormatAvailable(DibV5) ? DibV5 : Dib;
        limit = ImageCodec.MaxDib;
      }
      else if (IsClipboardFormatAvailable(UnicodeText))
      {
        format = UnicodeText;
        limit = (MaxTextLength + 1) * 2 + 64;
      }
      else return;

      var payload = ReadBlock(format, limit);
      // A delayed render may have changed the sequence while this window held the clipboard.
      // Re-check opt-outs before accepting the bytes. No clipboard handle escapes this scope.
      if (owner != GetClipboardOwner() || IgnoreByFormat() || policy != _policy || _stopped) return;
      _seen = GetClipboardSequenceNumber();
      if (payload == null || payload.Length == 0) return;
      if (Interlocked.Add(ref _bytes, payload.Length) > BufferLimit ||
          !_packets.TryAdd(new Packet(payload, format, policy, source, timestamp)))
      {
        Interlocked.Add(ref _bytes, -payload.Length);
        Report(CaptureIssue.Overloaded);
      }
    }
    catch (InvalidDataException) { Report(CaptureIssue.TooLarge); }
    catch (Exception) { Report(CaptureIssue.BadFormat); }
    finally { CloseClipboard(); }
  }

  private static bool IgnoreByFormat()
  {
    if (IsClipboardFormatAvailable(Exclude) || IsClipboardFormatAvailable(Ignore) ||
        IsClipboardFormatAvailable(Files)) return true;
    if (!IsClipboardFormatAvailable(History)) return false;
    // An opt-out or malformed opt-in takes precedence over all other formats.
    var block = ReadBlock(History, 64);
    return block == null || block.Length < 4 || BitConverter.ToUInt32(block, 0) != 1;
  }

  private static byte[]? ReadBlock(uint format, int limit)
  {
    var memory = GetClipboardData(format);
    if (memory == IntPtr.Zero) return null;
    ulong size = GlobalSize(memory).ToUInt64();
    if (size == 0) return null;
    if (size > (ulong)limit) throw new InvalidDataException();
    var pointer = GlobalLock(memory);
    if (pointer == IntPtr.Zero) return null;
    try
    {
      var bytes = new byte[(int)size];
      Marshal.Copy(pointer, bytes, 0, bytes.Length);
      return bytes;
    }
    finally { GlobalUnlock(memory); }
  }

  internal static string? ReadText(byte[] bytes)
  {
    int end = 0;
    while (end + 1 < bytes.Length && (bytes[end] != 0 || bytes[end + 1] != 0)) end += 2;
    if (end == 0 || end / 2 > MaxTextLength || end + 1 >= bytes.Length) return null;
    return new UnicodeEncoding(false, false, true).GetString(bytes, 0, end);
  }

  private void Consume()
  {
    foreach (var packet in _packets.GetConsumingEnumerable())
    {
      try
      {
        if (_stopped || packet.Policy != _policy) continue;
        string? text = null;
        ClipImage? image = null;
        if (packet.Format == UnicodeText)
        {
          text = ReadText(packet.Payload);
          if (text == null || packet.Policy.IsSensitive(text)) continue;
        }
        else
        {
          image = packet.Format == Png ? ImageCodec.FromPng(packet.Payload) : ImageCodec.FromDib(packet.Payload);
        }
        if (_stopped || packet.Policy != _policy) continue;
        try
        {
          _onItem(new CapturedItem(text, image, packet.Source, packet.Timestamp)).GetAwaiter().GetResult();
        }
        catch (Exception) { Report(CaptureIssue.SaveFailed); }
      }
      catch (Exception) { Report(CaptureIssue.BadFormat); }
      finally { Interlocked.Add(ref _bytes, -packet.Payload.Length); }
    }
  }

  private void Report(CaptureIssue issue)
  {
    if (!_stopped)
    {
      try { _onIssue(issue); }
      catch (Exception) { /* UI may be tearing down. Never retry by logging the payload. */ }
    }
  }

  public void Dispose()
  {
    if (_stopped) return;
    _stopped = true;
    var dispatcher = _dispatcher;
    if (dispatcher != null && !dispatcher.HasShutdownStarted)
      dispatcher.BeginInvokeShutdown(DispatcherPriority.Send);
  }

  private sealed class Packet(byte[] payload, uint format, CapturePolicy policy, string source, long timestamp)
  {
    public readonly byte[] Payload = payload;
    public readonly uint Format = format;
    public readonly CapturePolicy Policy = policy;
    public readonly string Source = source;
    public readonly long Timestamp = timestamp;
  }
}
