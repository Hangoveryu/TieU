using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TieU.Capture;

/// <summary>Archived bytes can carry metadata. Use ImageCodec.ForClipboard for external output.</summary>
public sealed class ClipImage
{
  public byte[] Png { get; }
  public byte[] Thumbnail { get; }
  public int Width { get; }
  public int Height { get; }

  internal ClipImage(byte[] png, byte[] thumbnail, int width, int height)
  {
    Png = png;
    Thumbnail = thumbnail;
    Width = width;
    Height = height;
  }
}

public static class ImageCodec
{
  internal sealed class ImageLimitException() : IOException("图片超出大小限制") { }
  public const int MaxPng = 32 * 1024 * 1024;
  internal const int MaxPixels = 16 * 1024 * 1024;
  internal const int MaxDib = 4 * MaxPixels + 65536;
  private const int MaxSide = 16384;
  private const int PreviewSide = 192;
  private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
  private static readonly uint[] CrcTable = CreateCrcTable();
  private const uint Header = 0x49484452, Palette = 0x504C5445, Data = 0x49444154,
    End = 0x49454E44, Alpha = 0x74524E53;

  // The importer verifies the checksum of the original archive, including ancillary chunks.
  public static ClipImage FromPng(byte[] bytes) => FromPng(bytes, false);

  internal static ClipImage FromClipboardPng(byte[] bytes) => FromPng(bytes, true);

  private static ClipImage FromPng(byte[] bytes, bool live)
  {
    var bitmap = Read(bytes, live, out int length, out byte[]? staticFrame);
    if (staticFrame != null) return MakeImage(staticFrame, bitmap);
    // Some owners round the global allocation up. Do not store bytes after IEND.
    if (length != bytes.Length)
    {
      var payload = new byte[length];
      Buffer.BlockCopy(bytes, 0, payload, 0, length);
      bytes = payload;
    }
    return MakeImage(bytes, bitmap);
  }

  public static ClipImage FromDib(byte[] dib) => FromPixels(BitmapInterop.Decode(dib));

  internal static ClipImage FromPixels(BitmapSource pixels) => MakeImage(Encode(pixels), pixels);

  public static BitmapSource Decode(byte[] png) => Read(png, false, out _, out _);

  public static byte[] ForClipboard(byte[] png) => ForClipboard(png, out _);

  public static (byte[] png, byte[] dib) ForTransfer(byte[] png)
  {
    var safe = ForClipboard(png, out var pixels);
    return (safe, BitmapInterop.Encode(pixels));
  }

  internal static byte[] ForClipboard(byte[] png, out BitmapSource pixels)
  {
    // Re-encode the exact visible frame even for imported archives. Never forward the raw
    // byte stream to another app, where metadata or animation might be interpreted.
    pixels = Decode(png);
    return Encode(pixels);
  }

  internal static void CheckDimensions(int width, int height)
  {
    if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || (long)width * height > MaxPixels)
      throw new ImageLimitException();
  }

  private static ClipImage MakeImage(byte[] png, BitmapSource image)
  {
    if (png.Length > MaxPng) throw new ImageLimitException();
    int w = image.PixelWidth, h = image.PixelHeight;
    double scale = Math.Min(1, (double)PreviewSide / Math.Max(w, h));
    BitmapSource small = image;
    if (scale < 1)
    {
      var transform = new ScaleTransform(Math.Max(1, Math.Round(w * scale)) / w,
                                         Math.Max(1, Math.Round(h * scale)) / h);
      small = new TransformedBitmap(image, transform);
    }
    return new ClipImage(png, Encode(small), w, h);
  }

  internal static byte[] Encode(BitmapSource image)
  {
    var encoder = new PngBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(image));
    using var stream = new LimitedPngStream();
    try { encoder.Save(stream); }
    catch (Exception) when (stream.Exceeded) { throw new ImageLimitException(); }
    if (stream.Exceeded) throw new ImageLimitException();

    // WIC can append optional chunks of its own. Return only the static image data.
    byte[] buffer = stream.GetBuffer();
    int pos = Signature.Length, written = pos;
    while (pos <= stream.Length - 12)
    {
      int size = BigEndian(buffer, pos);
      if (size < 0 || size > stream.Length - pos - 12) throw InvalidPng();
      uint type = unchecked((uint)BigEndian(buffer, pos + 4));
      if (type is Header or Palette or Data or Alpha or End)
      {
        if (pos != written) Buffer.BlockCopy(buffer, pos, buffer, written, size + 12);
        written += size + 12;
      }
      pos += size + 12;
      if (type == End)
      {
        stream.SetLength(written);
        return stream.ToArray();
      }
    }
    throw InvalidPng();
  }

  // Bound writes before MemoryStream doubles its backing allocation for a large noisy DIB.
  private sealed class LimitedPngStream : MemoryStream
  {
    public bool Exceeded { get; private set; }

    private void Check(long end)
    {
      if (end <= MaxPng) return;
      Exceeded = true;
      throw new ImageLimitException();
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
      Check(Position + count);
      base.Write(buffer, offset, count);
    }

    public override void WriteByte(byte value)
    {
      Check(Position + 1);
      base.WriteByte(value);
    }

    public override void SetLength(long value)
    {
      Check(value);
      base.SetLength(value);
    }
  }

  // Validate the envelope before WIC sees any bytes. The decoder receives only pixel-related
  // chunks, never compressed text, embedded color profiles, EXIF or APNG animation frames.
  private static BitmapSource Read(byte[] png, bool live, out int length, out byte[]? staticFrame)
  {
    staticFrame = null;
    if (png == null || png.Length < 45 || png.Length > MaxPng) throw InvalidPng();
    for (int i = 0; i < Signature.Length; i++)
      if (png[i] != Signature[i]) throw InvalidPng();

    using var stream = new MemoryStream(png.Length);
    stream.Write(Signature, 0, Signature.Length);
    int width = 0, height = 0, pos = 8;
    bool hasData = false, endedData = false, hasPalette = false, hasAlpha = false, filter = false;
    for (int chunks = 0; ; chunks++)
    {
      if (pos > png.Length - 12 || chunks >= 16384) throw InvalidPng();
      int size = BigEndian(png, pos);
      uint type = unchecked((uint)BigEndian(png, pos + 4));
      if (size < 0 || size > png.Length - pos - 12 || (pos == 8) != (type == Header)) throw InvalidPng();
      for (int j = pos + 4; j < pos + 8; ++j)
        if ((uint)((png[j] | 32) - 'a') > 25) throw InvalidPng();
      if ((type & 0x2000) != 0) throw InvalidPng();
      uint crc = 0xffffffff;
      for (int j = pos + 4; j < pos + 8 + size; ++j)
        crc = CrcTable[(byte)(crc ^ png[j])] ^ (crc >> 8);
      if (~crc != unchecked((uint)BigEndian(png, pos + 8 + size))) throw InvalidPng();
      if (type == Header)
      {
        if (size != 13) throw InvalidPng();
        width = BigEndian(png, pos + 8);
        height = BigEndian(png, pos + 12);
        CheckDimensions(width, height);
      }
      if (type == Data)
      {
        if (endedData) throw InvalidPng();
        hasData = true;
      }
      else if (hasData) endedData = true;
      if (type == Palette)
      {
        if (hasPalette || hasData || hasAlpha || size == 0 || size > 768 || size % 3 != 0) throw InvalidPng();
        hasPalette = true;
      }
      if (type == Alpha)
      {
        if (hasAlpha || hasData || size == 0 || size > 256) throw InvalidPng();
        hasAlpha = true;
      }
      if (type is Header or Palette or Data or Alpha or End)
      {
        stream.Write(png, pos, size + 12);
      }
      else if ((type & 0x20000000) == 0)
      {
        throw InvalidPng();
      }
      else if ((type, size) is not ((0x73524742, 1) or (0x67414D41, 4) or (0x70485973, 9)))
      {
        // sRGB, gAMA and pHYs are common fixed-size display hints. For other optional
        // chunks keep the original compressed pixels only, including APNG's default image.
        filter = true;
      }
      pos += size + 12;
      if (type == End)
      {
        if (!hasData || size != 0) throw InvalidPng();
        break;
      }
    }
    length = pos;
    if (live && filter) staticFrame = stream.ToArray();
    stream.Position = 0;
    var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile |
      BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
    BitmapSource frame = decoder.Frames[0];
    if (frame.PixelWidth != width || frame.PixelHeight != height) throw InvalidPng();
    // Strip metadata and normalize DPI. Keep unpremultiplied alpha for other clipboard clients.
    if (frame.Format != PixelFormats.Bgra32)
      frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
    return CreateFromRows(width, height, (pixels, y, rows) =>
      frame.CopyPixels(new Int32Rect(0, y, width, rows), pixels, width * 4, 0));
  }

  // Reuse at most one MiB of managed staging space instead of another full-size BGRA copy.
  internal static BitmapSource CreateFromRows(int width, int height, Action<byte[], int, int> fill)
  {
    CheckDimensions(width, height);
    int stride = checked(width * 4);
    int blockHeight = Math.Min(height, 1024 * 1024 / stride);
    var buffer = new byte[stride * blockHeight];
    if (blockHeight == height)
    {
      fill(buffer, 0, height);
      return CreatePixels(width, height, buffer);
    }
    var result = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
    for (int y = 0; y < height; y += blockHeight)
    {
      int rows = Math.Min(blockHeight, height - y);
      fill(buffer, y, rows);
      result.WritePixels(new Int32Rect(0, y, width, rows), buffer, stride, 0);
    }
    result.Freeze();
    return result;
  }

  internal static BitmapSource CreatePixels(int width, int height, byte[] pixels)
  {
    var result = BitmapSource.Create(width, height, 96, 96, PixelFormats.Bgra32, null, pixels, width * 4);
    result.Freeze();
    return result;
  }

  private static int BigEndian(byte[] bytes, int index) => bytes[index] << 24 |
    bytes[index + 1] << 16 | bytes[index + 2] << 8 | bytes[index + 3];

  private static InvalidDataException InvalidPng() => new("PNG 内容无效");

  private static uint[] CreateCrcTable()
  {
    var table = new uint[256];
    for (uint i = 0; i < 256; i++)
    {
      uint v = i;
      for (int j = 0; j < 8; j++) v = (v & 1) != 0 ? 0xedb88320 ^ (v >> 1) : v >> 1;
      table[i] = v;
    }
    return table;
  }
}
