using System;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TieU.Capture;

internal static class ImageFileCodec
{
  internal static ClipImage Decode(byte[] bytes, string extension)
  {
    if (bytes == null || bytes.Length < 13) throw Invalid();
    if (bytes.Length > ImageCodec.MaxPng) throw new ImageCodec.ImageLimitException();
    return extension?.ToLowerInvariant() switch
    {
      ".png" => ImageCodec.FromClipboardPng(bytes),
      ".bmp" => Bitmap(bytes),
      ".gif" => Gif(bytes),
      ".jpg" or ".jpeg" or ".jfif" => Jpeg(bytes),
      _ => throw Invalid()
    };
  }

  private static ClipImage Jpeg(byte[] bytes)
  {
    if (bytes[0] != 0xff || bytes[1] != 0xd8) throw Invalid();
    int BigEndian16(int at) => bytes[at] << 8 | bytes[at + 1];
    // Check the first frame dimensions before any pixel decode. Skip sized
    // metadata blocks instead of searching for a marker inside an EXIF thumbnail.
    int width = 0, height = 0, pos = 2;
    for (int segments = 0; ; ++segments)
    {
      if (segments >= 16384 || pos >= bytes.Length || bytes[pos++] != 0xff) throw Invalid();
      while (pos < bytes.Length && bytes[pos] == 0xff) ++pos;
      if (pos > bytes.Length - 3) throw Invalid();
      int marker = bytes[pos++], size = BigEndian16(pos);
      if (size < 2 || size > bytes.Length - pos) throw Invalid();
      if (marker is 0xc0 or 0xc1 or 0xc2)
      {
        if (width != 0 || size < 11) throw Invalid();
        height = BigEndian16(pos + 3);
        width = BigEndian16(pos + 5);
        ImageCodec.CheckDimensions(width, height);
      }
      pos += size;
      if (marker == 0xda) break;
    }
    if (width == 0) throw Invalid();
    while (pos < bytes.Length - 1 && BigEndian16(pos) != 0xffd9) ++pos;
    if (pos >= bytes.Length - 1) throw Invalid();

    using var stream = new MemoryStream(bytes, writable: false);
    var decoder = new JpegBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnDemand);
    var frame = decoder.Frames[0];
    if (frame.PixelWidth != width || frame.PixelHeight != height) throw Invalid();
    var orientation = (frame.Metadata as BitmapMetadata)?.GetQuery("/app1/ifd/{ushort=274}") as ushort?;
    var rotation = orientation switch
    {
      2 => new Matrix(-1, 0, 0, 1, 0, 0),
      3 => new Matrix(-1, 0, 0, -1, 0, 0),
      4 => new Matrix(1, 0, 0, -1, 0, 0),
      5 => new Matrix(0, 1, 1, 0, 0, 0),
      6 => new Matrix(0, 1, -1, 0, 0, 0),
      7 => new Matrix(0, -1, -1, 0, 0, 0),
      8 => new Matrix(0, -1, 1, 0, 0, 0),
      _ => Matrix.Identity
    };
    BitmapSource pixels = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
    if (!rotation.IsIdentity) pixels = new TransformedBitmap(pixels, new MatrixTransform(rotation));
    // Normalize DPI and strip metadata before encoding the full photo and preview.
    int w = pixels.PixelWidth;
    return ImageCodec.FromPixels(ImageCodec.CreateFromRows(w, pixels.PixelHeight, (buffer, y, rows) =>
      pixels.CopyPixels(new Int32Rect(0, y, w, rows), buffer, w * 4, 0)));
  }

  // WPF enumerates frames. Give the decoder just the first image, the palettes
  // and its transparency control, even if the file contains a long animation.
  private static ClipImage Gif(byte[] bytes)
  {
    if (bytes[0] != 'G' || bytes[1] != 'I' || bytes[2] != 'F' || bytes[3] != '8' ||
        (bytes[4] != '7' && bytes[4] != '9') || bytes[5] != 'a') throw Invalid();
    int width = BitConverter.ToUInt16(bytes, 6), height = BitConverter.ToUInt16(bytes, 8);
    ImageCodec.CheckDimensions(width, height);
    static int TableSize(byte packed) => (packed & 128) == 0 ? 0 : 6 << (packed & 7);
    int pos = 13 + TableSize(bytes[10]), header = pos, control = 0;
    void SkipBlocks()
    {
      while (pos < bytes.Length)
      {
        int length = bytes[pos++];
        if (length == 0) return;
        pos += length;
      }
      throw Invalid();
    }
    while (pos <= bytes.Length - 3 && bytes[pos] == 0x21)
    {
      if (bytes[pos + 1] == 0xf9)
      {
        if (pos > bytes.Length - 8 || bytes[pos + 2] != 4 || bytes[pos + 7] != 0) throw Invalid();
        control = pos;
      }
      pos += 2;
      SkipBlocks();
    }
    if (pos > bytes.Length - 10 || bytes[pos] != 0x2c) throw Invalid();
    int start = pos;
    int left = BitConverter.ToUInt16(bytes, pos + 1), top = BitConverter.ToUInt16(bytes, pos + 3);
    int w = BitConverter.ToUInt16(bytes, pos + 5), h = BitConverter.ToUInt16(bytes, pos + 7);
    if (w == 0 || h == 0 || left + w > width || top + h > height) throw Invalid();
    pos += 10 + TableSize(bytes[pos + 9]);
    if (pos > bytes.Length - 2 || bytes[pos++] is < 2 or > 8 || bytes[pos] == 0) throw Invalid();
    SkipBlocks();
    if (pos == bytes.Length || bytes[pos] is not (0x3b or 0x21 or 0x2c)) throw Invalid();
    using var stream = new MemoryStream(header + 8 + pos - start + 1);
    stream.Write(bytes, 0, header);
    if (control != 0) stream.Write(bytes, control, 8);
    stream.Write(bytes, start, pos - start);
    stream.WriteByte(0x3b);
    stream.Position = 0;
    var decoder = new GifBitmapDecoder(stream, BitmapCreateOptions.IgnoreColorProfile, BitmapCacheOption.OnLoad);
    var frame = decoder.Frames[0];
    if (frame.PixelWidth != w || frame.PixelHeight != h) throw Invalid();
    var colors = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
    return ImageCodec.FromPixels(ImageCodec.CreateFromRows(width, height, (pixels, y, rows) =>
    {
      if (width != w || height != h) Array.Clear(pixels, 0, pixels.Length);
      int first = Math.Max(top, y), last = Math.Min(y + rows, top + h);
      if (last > first) colors.CopyPixels(new Int32Rect(0, first - top, w, last - first),
        pixels, width * 4, ((first - y) * width + left) * 4);
    }));
  }

  // Only pass packed pixel data to our DIB reader. A linked BITMAPV5 profile
  // must never be handed to a component that might open the referenced file.
  private static ClipImage Bitmap(byte[] bytes)
  {
    if (bytes.Length < 54 || bytes[0] != 'B' || bytes[1] != 'M' ||
        BitConverter.ToUInt32(bytes, 2) != bytes.Length) throw Invalid();
    int header = BitConverter.ToInt32(bytes, 14);
    int depth = BitConverter.ToUInt16(bytes, 28);
    int compression = BitConverter.ToInt32(bytes, 30);
    int palette = BitConverter.ToInt32(bytes, 46);
    if (palette is < 0 or > 256 || header is not (40 or 52 or 56 or 108 or 124)) throw Invalid();
    if (palette == 0 && depth <= 8) palette = 1 << depth;
    int masks = header == 40 && compression != 0 ? (compression == 6 ? 16 : 12) : 0;
    int offset = 14 + header + masks + palette * 4;
    if (BitConverter.ToUInt32(bytes, 10) != offset || offset >= bytes.Length) throw Invalid();
    var dib = new byte[bytes.Length - 14];
    Buffer.BlockCopy(bytes, 14, dib, 0, dib.Length);
    return ImageCodec.FromDib(dib);
  }

  private static InvalidDataException Invalid() => new("不支持或损坏的图片文件");
}
