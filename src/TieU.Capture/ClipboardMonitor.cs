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
  internal uint Sequence { get; }
  internal CapturePolicy Policy { get; }

  internal CapturedItem(string? text, ClipImage? image, string source, long timestamp, CapturePolicy policy, uint sequence)
  {
    Text = text;
    Image = image;
    Source = source;
    CreatedAt = timestamp;
    Policy = policy;
    Sequence = sequence;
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

  /// <summary>Sequence and UTC milliseconds before filtering, including our own writes.
  /// Runs on the listener thread. Subscribers must not wait for the UI or storage.</summary>
  public event Action<uint, long>? ClipboardChanged;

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

  // Saving can be delayed by a database backup or import. Check the exact
  // snapshot again where the queued operation starts, even after a resume.
  public bool IsCurrent(CapturedItem item) => !_stopped && !item.Policy.Paused && item.Policy == _policy;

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
        long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        ClipboardChanged?.Invoke(sequence, timestamp);
        var policy = _policy;
        if (!policy.Paused && sequence != _policyBarrier)
          Read(sequence, policy, timestamp, 0);
      }));
    }
    return IntPtr.Zero;
  }

  private void Read(uint version, CapturePolicy policy, long timestamp, int attempt, IntPtr? checkedOwner = null)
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
          Read(version, policy, timestamp, attempt + 1, checkedOwner);
        }, _dispatcher!);
      return;
    }

    Packet? packet;
    IntPtr? verifyImage;
    try
    {
      // Keep UI callbacks, Unicode validation, secret detection and decoding outside the lock.
      try { packet = ReadOpen(version, policy, timestamp, checkedOwner, out verifyImage); }
      finally { CloseClipboard(); }
      // Delayed rendering can advance the sequence without a new copy.
      // Keep its original event time and never call subscribers under the lock.
      if (!_stopped && _seen != version) ClipboardChanged?.Invoke(_seen, timestamp);
      if (packet == null || _stopped || policy != _policy) return;
      if (verifyImage.HasValue)
      {
        // Office-style copies may have a picture of exactly the text we would suppress.
        // Check that text before asking the owner to render any image, then reacquire only
        // this sequence and owner. A failed guard never falls back to an unchecked image.
        uint sequence = _seen;
        string? text = ReadText(packet.Payload);
        if (text != null && !policy.IsSensitive(text))
          Read(sequence, policy, timestamp, attempt, verifyImage);
        return;
      }
      if (Interlocked.Add(ref _bytes, packet.Payload.Length) > BufferLimit || !_packets.TryAdd(packet))
      {
        Interlocked.Add(ref _bytes, -packet.Payload.Length);
        Report(CaptureIssue.Overloaded);
      }
    }
    catch (QueueFullException) { Report(CaptureIssue.Overloaded); }
    catch (InvalidDataException) { Report(CaptureIssue.TooLarge); }
    catch (Exception) { Report(CaptureIssue.BadFormat); }
  }

  private Packet? ReadOpen(uint version, CapturePolicy policy, long timestamp, IntPtr? checkedOwner,
    out IntPtr? verifyImage)
  {
    verifyImage = null;
    if (version != GetClipboardSequenceNumber() || _stopped || policy != _policy) return null;
    IntPtr owner = GetClipboardOwner();
    if (checkedOwner.HasValue && owner != checkedOwner.Value) return null;
    if (owner != IntPtr.Zero)
    {
      GetWindowThreadProcessId(owner, out uint pid);
      if (pid == GetCurrentProcessId()) return null;
    }
    string source = AppName(owner);
    string foreground = AppName(GetForegroundWindow());
    // Even reading a privacy format via GetClipboardData may trigger delayed rendering.
    if (policy.Blocks(source, foreground)) return null;
    bool knownOwner = source.Length != 0;
    if (source.Length == 0) source = foreground;
    if (!policy.RememberSource) source = string.Empty;

    uint format = 0;
    if (policy.CaptureImages)
    {
      if (IsClipboardFormatAvailable(Png)) format = Png;
      else if (IsClipboardFormatAvailable(DibV5)) format = DibV5;
      else if (IsClipboardFormatAvailable(Dib)) format = Dib;
      else if (policy.CaptureImageFiles && knownOwner && IsClipboardFormatAvailable(Files)) format = Files;
    }
    bool hasImage = format != 0;
    if (IgnoreByFormat(hasImage) || _stopped || policy != _policy || owner != GetClipboardOwner()) return null;
    if (!hasImage)
    {
      if (checkedOwner.HasValue || !IsClipboardFormatAvailable(UnicodeText)) return null;
      format = UnicodeText;
    }
    else if (!checkedOwner.HasValue && policy.ProtectSecrets && IsClipboardFormatAvailable(UnicodeText))
    {
      verifyImage = owner;
      format = UnicodeText;
    }

    if (_packets.Count >= _packets.BoundedCapacity) throw new QueueFullException();
    int limit = format == UnicodeText ? (MaxTextLength + 1) * 2 + 64 :
      format == Files ? ImageFileDrop.MaxBytes :
      format == Png ? ImageCodec.MaxPng : ImageCodec.MaxDib;
    var payload = ReadBlock(format, limit, BufferLimit - Volatile.Read(ref _bytes));
    // A delayed render can change the sequence. Never keep a clipboard handle beyond this lock.
    if (_stopped || policy != _policy || owner != GetClipboardOwner() || IgnoreByFormat(hasImage)) return null;
    _seen = GetClipboardSequenceNumber();
    if (payload == null || payload.Length == 0) return null;
    return new Packet(payload, format, policy, source, timestamp, _seen);
  }

  private sealed class QueueFullException : Exception { }

  private static bool IgnoreByFormat(bool hasImage)
  {
    if (IsClipboardFormatAvailable(Exclude) || IsClipboardFormatAvailable(Ignore)) return true;
    // A disabled or ineligible file copy must never fall back to its text representation.
    bool files = IsClipboardFormatAvailable(Files);
    if (files && !hasImage) return true;
    // Treat an opt-out as private even for a future explicit history transfer.
    if (OptsOut(History) || OptsOut(Cloud)) return true;
    if (!files || !IsClipboardFormatAvailable(PreferredDropEffect)) return false;
    var effect = ReadBlock(PreferredDropEffect, 64);
    const uint copy = 1, move = 2;
    return effect == null || effect.Length < 4 || (BitConverter.ToUInt32(effect, 0) & (copy | move)) != copy;
  }

  internal static bool OptsOut(uint format)
  {
    if (!IsClipboardFormatAvailable(format)) return false;
    var block = ReadBlock(format, 64);
    return block == null || block.Length < 4 || BitConverter.ToUInt32(block, 0) != 1;
  }

  internal static byte[]? ReadBlock(uint format, int limit, int available = int.MaxValue)
  {
    var memory = GetClipboardData(format);
    if (memory == IntPtr.Zero) return null;
    ulong size = GlobalSize(memory).ToUInt64();
    if (size == 0) return null;
    if (size > (ulong)limit) throw new InvalidDataException();
    if (available <= 0 || size > (ulong)available) throw new QueueFullException();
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
    // A terminated empty caption is valid for a picture. Unreadable captions must
    // still fail the privacy check, and empty text alone is never a history item.
    if (end / 2 > MaxTextLength || end + 1 >= bytes.Length) return null;
    return new UnicodeEncoding(false, false, true).GetString(bytes, 0, end);
  }

  private void Consume()
  {
    foreach (var packet in _packets.GetConsumingEnumerable())
    {
      try
      {
        if (_stopped || packet.Policy != _policy) continue;
        if (packet.Format == Files)
        {
          CaptureFiles(packet);
          continue;
        }
        string? text = null;
        ClipImage? image = null;
        if (packet.Format == UnicodeText)
        {
          text = ReadText(packet.Payload);
          if (text == null || text.Length == 0 || packet.Policy.IsSensitive(text)) continue;
        }
        else
        {
          image = packet.Format == Png ? ImageCodec.FromClipboardPng(packet.Payload) : ImageCodec.FromDib(packet.Payload);
        }
        Deliver(packet, text, image);
      }
      catch (ImageCodec.ImageLimitException) { Report(CaptureIssue.TooLarge); }
      catch (Exception) { Report(CaptureIssue.BadFormat); }
      finally { Interlocked.Add(ref _bytes, -packet.Payload.Length); }
    }
  }

  private void CaptureFiles(Packet packet)
  {
    // Never keep a file handle across decoding or a potentially slow database save.
    foreach (string path in ImageFileDrop.Parse(packet.Payload))
    {
      if (_stopped || packet.Policy != _policy) return;
      try
      {
        var bytes = LocalImageFile.Read(path);
        if (bytes == null || _stopped || packet.Policy != _policy) continue;
        Deliver(packet, null, ImageFileCodec.Decode(bytes, Path.GetExtension(path)));
      }
      catch (ImageCodec.ImageLimitException) { Report(CaptureIssue.TooLarge); }
      catch (Exception) { Report(CaptureIssue.BadFormat); }
    }
  }

  private void Deliver(Packet packet, string? text, ClipImage? image)
  {
    if (_stopped || packet.Policy != _policy) return;
    try
    {
      _onItem(new CapturedItem(text, image, packet.Source, packet.Timestamp, packet.Policy, packet.Sequence))
        .GetAwaiter().GetResult();
    }
    catch (Exception) { Report(CaptureIssue.SaveFailed); }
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

  private sealed class Packet(byte[] payload, uint format, CapturePolicy policy, string source, long timestamp, uint sequence)
  {
    public readonly byte[] Payload = payload;
    public readonly uint Format = format;
    public readonly uint Sequence = sequence;
    public readonly CapturePolicy Policy = policy;
    public readonly string Source = source;
    public readonly long Timestamp = timestamp;
  }
}
