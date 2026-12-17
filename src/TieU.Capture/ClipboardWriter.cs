using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using static TieU.Capture.ClipboardNative;

namespace TieU.Capture;

/// <summary>Explicit user actions only. A non-zero sequence is required for the paste step.</summary>
public static class ClipboardWriter
{
  private static readonly int[] Delays = { 10, 20, 40, 80, 120 };
  public static uint CurrentSequence => GetClipboardSequenceNumber();

  public static Task<uint> WriteTextAsync(IntPtr owner, string value, Func<bool> current)
  {
    if (string.IsNullOrEmpty(value) || value.Length > ClipboardMonitor.MaxTextLength || value.IndexOf('\0') >= 0)
      throw new ArgumentException("文本为空或超出限制");
    var bytes = new UnicodeEncoding(false, false, true).GetBytes(value + '\0');
    return PublishAsync(owner, current, GetClipboardSequenceNumber(), (UnicodeText, bytes));
  }

  public static async Task<uint> WriteImageAsync(IntPtr owner, byte[] bytes, Func<bool> current)
  {
    uint before = GetClipboardSequenceNumber();
    var dib = await Task.Run(() => BitmapInterop.Encode(ImageCodec.Decode(bytes)));
    return await PublishAsync(owner, current, before, (Png, bytes), (Dib, dib));
  }

  private static async Task<uint> PublishAsync(IntPtr owner, Func<bool> current, uint before,
    params (uint Format, byte[] Data)[] formats)
  {
    GetWindowThreadProcessId(owner, out uint pid);
    if (owner == IntPtr.Zero || pid != GetCurrentProcessId()) throw new ArgumentException("无效的应用窗口");
    if (!current()) return 0;
    var blocks = new List<Block>();
    try
    {
      // Prepare memory before emptying. Advertise opt-outs first so a failed write cannot
      // leave a partial item with no history or cloud protection markers.
      var zero = new byte[4];
      blocks.Add(new Block(Exclude, zero));
      blocks.Add(new Block(History, zero));
      blocks.Add(new Block(Cloud, zero));
      blocks.Add(new Block(Ignore, zero));
      foreach (var format in formats) blocks.Add(new Block(format.Format, format.Data));

      for (int attempt = 0; ; ++attempt)
      {
        if (!current() || GetClipboardSequenceNumber() != before) return 0;
        if (OpenClipboard(owner)) break;
        if (attempt >= Delays.Length) throw new InvalidOperationException("剪贴板正忙");
        await Task.Delay(Delays[attempt]);
      }
      try
      {
        if (!current() || GetClipboardSequenceNumber() != before) return 0;
        if (!EmptyClipboard()) throw new InvalidOperationException("无法写入剪贴板");
        foreach (var block in blocks) block.Transfer();
      }
      finally { CloseClipboard(); }
      // Closing can synthesize formats and increment the sequence again. Use the final
      // number only if this exact owner still holds it across two consecutive reads.
      uint sequence = GetClipboardSequenceNumber();
      return sequence != before && GetClipboardOwner() == owner &&
        GetClipboardSequenceNumber() == sequence ? sequence : 0;
    }
    finally
    {
      foreach (var block in blocks) block.Dispose();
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
