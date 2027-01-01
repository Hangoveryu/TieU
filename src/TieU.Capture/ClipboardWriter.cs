using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Threading;
using static TieU.Capture.ClipboardNative;

namespace TieU.Capture;

/// <summary>User actions and opt-in text sync. Only explicit actions may trigger a paste.</summary>
public static class ClipboardWriter
{
  private static readonly int[] Delays = { 10, 20, 40, 80, 120 };
  private static readonly int[] SyncDelays = { 10, 20, 40, 80, 100, 100, 100, 100, 100 };
  private static readonly Lazy<Task<HwndSource>> Host = new(StartThread);
  private static int _busy;
  public static uint CurrentSequence => GetClipboardSequenceNumber();

  // Only establish eligibility. Do not request delayed data or inspect contents.
  public static bool IsStillEmpty(uint sequence)
  {
    // Zero can be a pristine window station or a permissions failure. Prove
    // access by opening it and enumerating formats, never by sequence alone.
    if (CurrentSequence != sequence || !OpenClipboard(IntPtr.Zero)) return false;
    try
    {
      return EnumClipboardFormats(0) == 0 && Marshal.GetLastWin32Error() == 0 && CurrentSequence == sequence;
    }
    finally { CloseClipboard(); }
  }

  public static async Task<IntPtr> GetOwnerAsync() => (await Host.Value).Handle;

  public static Task<uint> WriteTextAsync(IntPtr owner, string value, Func<bool> current,
    uint? expectedSequence = null, ClipboardRequest? request = null) =>
    WriteText(owner, value, current, expectedSequence, request, null);

  /// <summary>Replace an older, unprotected item. The final current() check runs on the writer STA
  /// under the clipboard lock, so the callback must be thread-safe and never wait for UI.</summary>
  public static async Task<(uint Sequence, SyncWriteStatus Status)> WriteSyncedTextAsync(
    IntPtr owner, string text, Func<bool> current,
    uint? expectedSequence, ClipboardRequest? request, CapturePolicy? policy = null, bool allowCodes = false,
    bool requireEmpty = false)
  {
    if (expectedSequence == null || (expectedSequence == 0 && !requireEmpty) || request?.Active != true)
      return (0, SyncWriteStatus.Cancelled);
    var guard = new SyncGuard(policy ?? SyncGuard.DefaultPolicy, allowCodes, requireEmpty);
    uint written = await WriteText(owner, text, current, expectedSequence, request, guard);
    if (written != 0) return (written, SyncWriteStatus.Updated);
    return (0, CurrentSequence != expectedSequence ? SyncWriteStatus.Changed : guard.Status);
  }

  private static Task<uint> WriteText(IntPtr owner, string value, Func<bool> current,
    uint? expectedSequence, ClipboardRequest? request, SyncGuard? sync)
  {
    if (string.IsNullOrEmpty(value) || value.Length > ClipboardMonitor.MaxTextLength || value.IndexOf('\0') >= 0)
      throw new ArgumentException("文本为空或超出限制");
    return WriteAsync(owner, current, expectedSequence, request, blocks =>
      blocks.Add(new Block(UnicodeText, new UnicodeEncoding(false, false, true).GetBytes(value + '\0'))),
      sync);
  }

  public static Task<uint> WriteImageAsync(IntPtr owner, byte[] bytes, Func<bool> current,
    uint? expectedSequence = null, ClipboardRequest? request = null) =>
    WriteAsync(owner, current, expectedSequence, request, blocks =>
    {
      var image = ImageCodec.ForTransfer(bytes);
      blocks.Add(new Block(Png, image.png));
      blocks.Add(new Block(Dib, image.dib));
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
    ClipboardRequest? request, Action<List<Block>> prepare, SyncGuard? sync = null)
  {
    uint before = GetClipboardSequenceNumber();
    IntPtr previousOwner = GetClipboardOwner();
    if (GetClipboardSequenceNumber() != before || (expectedSequence.HasValue && expectedSequence.Value != before))
      return 0;
    GetWindowThreadProcessId(owner, out uint pid);
    if (owner == IntPtr.Zero || pid != GetCurrentProcessId()) throw new ArgumentException("无效的应用窗口");
    if (request?.Active == false || !current()) return 0;
    if (Interlocked.CompareExchange(ref _busy, 1, 0) != 0)
    {
      if (sync != null) sync.Status = SyncWriteStatus.Busy;
      return 0;
    }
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
        var delays = sync == null ? Delays : SyncDelays;
        int budget = sync == null ? 450 : 800;
        var write = host.Dispatcher.InvokeAsync(() =>
        {
          for (int attempt = 0; ; ++attempt)
          {
            if (request?.Active == false || cancelled.IsCancellationRequested || GetClipboardSequenceNumber() != before ||
                timer.ElapsedMilliseconds >= budget) return 0u;
            if (OpenClipboard(host.Handle)) break;
            if (attempt >= delays.Length)
            {
              if (sync == null) throw new InvalidOperationException("剪贴板正忙");
              sync.Status = SyncWriteStatus.Busy;
              return 0u;
            }
            Thread.Sleep(delays[attempt]);
          }
          try
          {
            Interlocked.Exchange(ref committing, 1);
            // Sync must never displace a protected item. Reading delayed text can
            // change the sequence or outlive consent, so recheck all guards after the read.
            if (sync != null && (GetClipboardOwner() != previousOwner ||
                GetClipboardSequenceNumber() != before || !current() || request?.Active != true ||
                !sync.CanReplace(previousOwner, host.Handle) || !current()))
              return 0u;
            // The UI may have cancelled after the last failed OpenClipboard.
            // Recheck under the lock without accessing WPF from this thread.
            if (GetClipboardOwner() != previousOwner || GetClipboardSequenceNumber() != before ||
                timer.ElapsedMilliseconds >= budget || cancelled.IsCancellationRequested || request?.Active == false)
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
        // Once a sync write committed, report its exact sequence even if the previous
        // owner was slow to acknowledge. This path never sends a paste keystroke.
        return sync != null || (timer.ElapsedMilliseconds < budget && !cancelled.IsCancellationRequested &&
          request?.Active != false) ? result : 0;
      }
      finally { foreach (var block in blocks) block.Dispose(); }
    }
    finally { Interlocked.Exchange(ref _busy, 0); }
  }

  private sealed class SyncGuard(CapturePolicy policy, bool allowCodes, bool requireEmpty)
  {
    internal SyncWriteStatus Status = SyncWriteStatus.Cancelled;
    internal static readonly CapturePolicy DefaultPolicy = new();
    private static readonly HashSet<uint> Pictures = new()
    {
      2 /* CF_BITMAP */, Dib, DibV5, Png, Format("image/png"), Format("JFIF"),
      Format("image/jpeg"), Format("GIF"), Format("image/gif"), Format("image/webp"),
      // WPF SetImage also advertises both managed representations of CF_BITMAP.
      // Recognize their names only. Never deserialize these formats.
      Format("System.Drawing.Bitmap"), Format("System.Windows.Media.Imaging.BitmapSource")
    };
    private static readonly HashSet<uint> TextAlternatives = new()
    {
      AnsiText, OemText, Format("Rich Text Format"),
      Format("Rich Text Format Without Objects"), Format("text/html"), Format("text/plain"),
      Format("UniformResourceLocator"), Format("UniformResourceLocatorW"), Format("text/x-moz-url")
    };
    private static readonly HashSet<uint> Metadata = new()
    {
      Locale, 9 /* CF_PALETTE */, Format("DataObject"), Format("Ole Private Data"),
      Format("WebKit Smart Paste Format"), Format("Chromium internal source RFH token")
    };
    private static readonly uint WebSource = Format("Chromium internal source URL");
    private static readonly uint WebCustom = Format("Chromium Web Custom MIME Data Format");
    private static readonly uint Html = Format("HTML Format");
    private static readonly HashSet<uint> FileFormats = new()
    {
      Files, PreferredDropEffect, Format("FileGroupDescriptor"), Format("FileGroupDescriptorW"),
      Format("FileContents"), Format("Shell IDList Array")
    };

    private bool Block(SyncWriteStatus reason)
    {
      Status = reason;
      return false;
    }

    // Inspect format IDs only. Never render an image, HTML or RTF to decide
    // whether to replace it. Rich text must offer a checkable text fallback.
    private bool KnownFormats(bool own, out bool empty, out bool unicode)
    {
      empty = true;
      unicode = false;
      bool alternative = false, picture = false;
      bool webCustom = false, webSource = false, html = false;
      uint format = 0;
      while ((format = EnumClipboardFormats(format)) != 0)
      {
        empty = false;
        if (format == UnicodeText) unicode = true;
        else if (Pictures.Contains(format)) picture = true;
        else if (format == WebCustom) webCustom = true;
        else if (format == WebSource) webSource = true;
        else if (format == Html) html = alternative = true;
        else if (TextAlternatives.Contains(format)) alternative = true;
        else if (Metadata.Contains(format)) continue;
        else if (format == History || format == Cloud) continue;
        else if (format == Exclude || format == Ignore)
        {
          if (!own) return Block(SyncWriteStatus.Protected);
        }
        else return Block(FileFormats.Contains(format) ? SyncWriteStatus.FileOperation : SyncWriteStatus.UnknownFormat);
      }
      // A web page can attach arbitrary MIME data. Accept that container only
      // alongside a checkable browser rich-text copy. Never request its payload,
      // originating URL, HTML or frame token, or use them to establish trust.
      if (Marshal.GetLastWin32Error() != 0 || (webCustom && !(unicode && html && webSource)) ||
          !(empty || unicode || (picture && !alternative))) return Block(SyncWriteStatus.UnknownFormat);
      return true;
    }

    internal bool CanReplace(IntPtr owner, IntPtr writer)
    {
      string foreground = AppName(GetForegroundWindow());
      string source = owner == IntPtr.Zero ? foreground : AppName(owner);
      if (policy.Blocks(source, foreground) || (!policy.ProtectSecrets && DefaultPolicy.Blocks(source, foreground)))
        return Block(SyncWriteStatus.Protected);
      try
      {
        if (!KnownFormats(owner == writer, out bool empty, out bool unicode)) return false;
        if (requireEmpty && !empty) return Block(SyncWriteStatus.Changed);
        if (!empty && (owner == IntPtr.Zero || source.Length == 0)) return Block(SyncWriteStatus.UnknownSource);
        if (owner != writer && (ClipboardMonitor.OptsOut(History) || ClipboardMonitor.OptsOut(Cloud)))
          return Block(SyncWriteStatus.Protected);
        if (!unicode) return KnownFormats(owner == writer, out _, out bool addedText) && !addedText;
        var bytes = ClipboardMonitor.ReadBlock(UnicodeText, (ClipboardMonitor.MaxTextLength + 1) * 2 + 64);
        string? text = bytes == null ? null : ClipboardMonitor.ReadText(bytes);
        if (text == null || !(CapturePolicy.MatchesKind(text, verificationCode: false)
            || (allowCodes && CapturePolicy.MatchesKind(text, verificationCode: true))))
          return Block(SyncWriteStatus.Protected);
        if (owner != writer && (ClipboardMonitor.OptsOut(History) || ClipboardMonitor.OptsOut(Cloud)))
          return Block(SyncWriteStatus.Protected);
        return KnownFormats(owner == writer, out _, out bool stillText) && stillText;
      }
      catch (Exception e) when (e is InvalidDataException or DecoderFallbackException)
      { return Block(SyncWriteStatus.Protected); }
    }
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
