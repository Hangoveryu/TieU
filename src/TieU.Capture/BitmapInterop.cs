using System;
using System.IO;
using System.Windows.Media.Imaging;

namespace TieU.Capture;

// A packed DIB is a memory block, not a BMP file. Validate offsets before reading pixels.
// Do not let a linked V5 profile open an arbitrary local file or network resource.
internal static class BitmapInterop
{
  internal static BitmapSource Decode(byte[] input)
  {
    if (input == null || input.Length < 40 || input.Length > ImageCodec.MaxDib) throw InvalidDib();
    int header = BitConverter.ToInt32(input, 0);
    if (header is not (40 or 52 or 56 or 108 or 124) || input.Length < header ||
        BitConverter.ToUInt16(input, 12) != 1)
      throw InvalidDib();
    int width = BitConverter.ToInt32(input, 4), signedHeight = BitConverter.ToInt32(input, 8);
    if (signedHeight == int.MinValue) throw InvalidDib();
    int height = Math.Abs(signedHeight);
    ImageCodec.CheckDimensions(width, height);
    int bpp = BitConverter.ToUInt16(input, 14), compression = BitConverter.ToInt32(input, 16);
    if (bpp is not (1 or 4 or 8 or 16 or 24 or 32)) throw InvalidDib();
    if (compression != 0 && !(compression is 3 or 6 && bpp is 16 or 32)) throw InvalidDib();

    int palette = BitConverter.ToInt32(input, 32);
    if (palette == 0 && bpp <= 8) palette = 1 << bpp;
    if (palette < 0 || palette > (bpp <= 8 ? 1 << bpp : 256)) throw InvalidDib();
    int masks = header == 40 && compression != 0 ? (compression == 6 ? 16 : 12) : 0;
    int offset = header + masks + palette * 4;
    int stride = ((width * bpp + 31) / 32) * 4;
    if ((long)offset + (long)height * stride > input.Length) throw InvalidDib();

    uint r = 0xff0000, g = 0x00ff00, b = 0x0000ff, a = 0;
    if (compression != 0)
    {
      r = BitConverter.ToUInt32(input, 40);
      g = BitConverter.ToUInt32(input, 44);
      b = BitConverter.ToUInt32(input, 48);
      if (header >= 56 || masks == 16) a = BitConverter.ToUInt32(input, 52);
      if (compression == 6 && a == 0) throw InvalidDib();
      if (bpp == 32 && (r != 0xff0000 || g != 0xff00 || b != 0xff || a is not (0 or 0xff000000)))
        throw InvalidDib();
      if (bpp == 16 && (r != 0xf800 || g != 0x7e0 || b != 0x1f) &&
          (r != 0x7c00 || g != 0x03e0 || b != 0x1f)) throw InvalidDib();
      if (bpp == 16 && a != 0 && (a != 0x8000 || g != 0x03e0)) throw InvalidDib();
    }

    return ImageCodec.CreateFromRows(width, height, (result, top, rows) =>
    {
      for (int y = top; y < top + rows; y++)
      {
        int row = offset + (signedHeight > 0 ? height - 1 - y : y) * stride;
        int dest = (y - top) * width * 4;
        if (bpp == 32)
        {
          Buffer.BlockCopy(input, row, result, dest, width * 4);
          // BI_RGB's high byte is reserved. In particular, a normal screenshot may be all zero.
          if (a == 0)
            for (int end = dest + width * 4; dest < end; dest += 4) result[dest + 3] = 255;
          continue;
        }
        for (int x = 0; x < width; x++, dest += 4)
        {
          if (bpp == 16)
          {
            int pixel = BitConverter.ToUInt16(input, row + 2 * x);
            bool rgb565 = g == 0x7e0;
            result[dest] = (byte)((pixel & 31) * 255 / 31);
            result[dest + 1] = (byte)(rgb565 ? (pixel >> 5 & 63) * 255 / 63 : (pixel >> 5 & 31) * 255 / 31);
            result[dest + 2] = (byte)((pixel >> (rgb565 ? 11 : 10) & 31) * 255 / 31);
            result[dest + 3] = (byte)(a == 0 || (pixel & 0x8000) != 0 ? 255 : 0);
            continue;
          }
          int src = row + x * 3;
          if (bpp < 16)
          {
            int color = input[row + (x * bpp / 8)] >> (8 - bpp - x * bpp % 8) & ((1 << bpp) - 1);
            if (color >= palette) throw InvalidDib();
            src = header + 4 * color;
          }
          result[dest] = input[src];
          result[dest + 1] = input[src + 1];
          result[dest + 2] = input[src + 2];
          result[dest + 3] = 255;
        }
      }
    });
  }

  internal static byte[] Encode(BitmapSource image)
  {
    int width = image.PixelWidth, height = image.PixelHeight;
    ImageCodec.CheckDimensions(width, height);
    int stride = width * 4;
    var bytes = new byte[40 + stride * height];
    using (var writer = new BinaryWriter(new MemoryStream(bytes)))
    {
      writer.Write(40);
      writer.Write(width);
      writer.Write(height);
      writer.Write((short)1);
      writer.Write((short)32);
      writer.Write(0);
      writer.Write(stride * height);
    }
    // Positive height, bottom-up BGRA for legacy Win32 clients. PNG retains transparency.
    var line = new byte[stride];
    for (int y = 0; y < height; y++)
    {
      image.CopyPixels(new System.Windows.Int32Rect(0, y, width, 1), line, stride, 0);
      for (int i = 0; i < line.Length; i += 4)
      {
        int alpha = line[i + 3];
        if (alpha == 255) continue;
        for (int channel = i; channel < i + 3; channel++)
          line[channel] = (byte)(255 - (alpha * (255 - line[channel]) + 127) / 255);
        line[i + 3] = 255;
      }
      Buffer.BlockCopy(line, 0, bytes, 40 + (height - 1 - y) * stride, stride);
    }
    return bytes;
  }

  private static InvalidDataException InvalidDib() => new("不支持或损坏的位图");
}
