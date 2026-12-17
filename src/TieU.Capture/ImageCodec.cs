using System;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TieU.Capture;

/// <summary>Only single raster images enter history. No paths, OLE objects or external profiles.</summary>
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
  public const int MaxPng = 32 * 1024 * 1024;
  internal const int MaxPixels = 16 * 1024 * 1024;
  internal const int MaxDib = 4 * MaxPixels + 65536;
  private const int MaxSide = 16384;
  private const int PreviewSide = 192;
  private static readonly byte[] Signature = { 137, 80, 78, 71, 13, 10, 26, 10 };
  private static readonly uint[] CrcTable = CreateCrcTable();

  public static ClipImage FromPng(byte[] bytes)
  {
    var bitmap = Read(bytes, out int length);
    // Some owners round the global allocation up. Do not store bytes after IEND.
    if (length != bytes.Length)
    {
      var payload = new byte[length];
      Buffer.BlockCopy(bytes, 0, payload, 0, length);
      bytes = payload;
    }
    return MakeImage(bytes, bitmap);
  }

  public static ClipImage FromDib(byte[] dib)
  {
    var pixels = BitmapInterop.Decode(dib);
    return MakeImage(Encode(pixels), pixels);
  }

  public static BitmapSource Decode(byte[] png) => Read(png, out _);

  internal static void CheckDimensions(int width, int height)
  {
    if (width <= 0 || height <= 0 || width > MaxSide || height > MaxSide || (long)width * height > MaxPixels)
      throw new InvalidDataException("图片尺寸超出限制");
  }

  private static ClipImage MakeImage(byte[] png, BitmapSource image)
  {
    if (png.Length > MaxPng) throw new InvalidDataException("图片太大");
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
    using var stream = new MemoryStream();
    encoder.Save(stream);
    if (stream.Length > MaxPng) throw new InvalidDataException("PNG 超出限制");
    return stream.ToArray();
  }

  // Validate the envelope before WIC sees any bytes. The decoder receives only pixel-related
  // chunks, never compressed text, embedded color profiles, EXIF or APNG animation frames.
  private static BitmapSource Read(byte[] png, out int length)
  {
    if (png == null || png.Length < 45 || png.Length > MaxPng) throw InvalidPng();
    for (int i = 0; i < Signature.Length; i++)
      if (png[i] != Signature[i]) throw InvalidPng();

    using var stream = new MemoryStream(png.Length);
    stream.Write(Signature, 0, Signature.Length);
    const uint Header = 0x49484452, Palette = 0x504C5445, Data = 0x49444154,
      End = 0x49454E44, Alpha = 0x74524E53;
    int width = 0, height = 0, pos = 8;
    bool hasData = false;
    for (int chunks = 0; ; chunks++)
    {
      if (pos > png.Length - 12 || chunks >= 16384) throw InvalidPng();
      int size = BigEndian(png, pos);
      uint type = unchecked((uint)BigEndian(png, pos + 4));
      if (size < 0 || size > png.Length - pos - 12 || (pos == 8) != (type == Header)) throw InvalidPng();
      if (type == Header)
      {
        if (size != 13) throw InvalidPng();
        width = BigEndian(png, pos + 8);
        height = BigEndian(png, pos + 12);
        CheckDimensions(width, height);
      }
      if (type == Data) hasData = true;
      if (type is Header or Palette or Data or Alpha or End)
      {
        if ((type is Palette or Alpha) && size > 768) throw InvalidPng();
        uint crc = 0xffffffff;
        for (int j = pos + 4; j < pos + 8 + size; ++j)
          crc = CrcTable[(byte)(crc ^ png[j])] ^ (crc >> 8);
        if (~crc != unchecked((uint)BigEndian(png, pos + 8 + size))) throw InvalidPng();
        stream.Write(png, pos, size + 12);
      }
      else if ((type & 0x20000000) == 0)
      {
        throw InvalidPng();
      }
      pos += size + 12;
      if (type == End)
      {
        if (!hasData || size != 0) throw InvalidPng();
        break;
      }
    }
    length = pos;
    stream.Position = 0;
    var decoder = new PngBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile |
      BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
    BitmapSource frame = decoder.Frames[0];
    if (frame.PixelWidth != width || frame.PixelHeight != height) throw InvalidPng();
    // Strip metadata and normalize DPI. Keep unpremultiplied alpha for other clipboard clients.
    int stride = checked(width * 4);
    var pixels = new byte[stride * height];
    if (frame.Format != PixelFormats.Bgra32)
      frame = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
    frame.CopyPixels(pixels, stride, 0);
    return CreatePixels(width, height, pixels);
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
