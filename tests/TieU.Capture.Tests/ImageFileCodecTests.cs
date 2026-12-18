using System;
using System.IO;
using System.Linq;
using System.Windows.Media.Imaging;
using TieU.Capture;

namespace TieU.Capture.Tests;

internal static partial class Program
{
  private static void ImageFileCodecTests()
  {
    var png = ImageFileCodec.Decode(Animated, ".PnG");
    CheckSafePng(png.Png);
    Check(Pixels(ImageCodec.Decode(png.Png)).SequenceEqual(new byte[] { 0, 0, 255, 255 }),
      "APNG file keeps only the visible static image");
    Invalid(() => ImageFileCodec.Decode(Icon, ".jpg"), "PNG disguised as JPEG");
    Invalid(() => ImageFileCodec.Decode(Icon, ".txt"), "non-image extension");
    Invalid(() => ImageFileCodec.Decode(new byte[0], ".png"), "empty file");

    var bmp = new byte[62];
    bmp[0] = 66;
    bmp[1] = 77;
    bmp[2] = 62;
    bmp[10] = 54;
    SampleDib(2, 1, 24).CopyTo(bmp, 14);
    bmp[54] = 30;
    bmp[59] = 80;
    var picture = ImageFileCodec.Decode(bmp, ".BMP");
    Check(Pixels(ImageCodec.Decode(picture.Png)).SequenceEqual(new byte[] { 30, 0, 0, 255, 0, 0, 80, 255 }),
      "BMP respects row padding and opaque pixels");
    bmp[10] = 4;
    Invalid(() => ImageFileCodec.Decode(bmp, ".bmp"), "BMP points into file header");
    bmp[10] = 54;
    Invalid(() => ImageFileCodec.Decode(bmp.Take(60).ToArray(), ".bmp"), "truncated BMP");
    var v5 = new byte[154];
    Buffer.BlockCopy(bmp, 0, v5, 0, 54);
    v5[2] = 154;
    v5[10] = 138;
    v5[14] = 124;
    BitConverter.GetBytes(0x4c494e4b).CopyTo(v5, 14 + 56);  // PROFILE_LINKED
    v5[14 + 112] = 132;
    v5[14 + 116] = 8;
    Buffer.BlockCopy(bmp, 54, v5, 138, 8);
    byte[] profile = { 97, 98, 99, 46, 105, 99, 99, 0 };
    profile.CopyTo(v5, 146);
    var unprofiled = ImageFileCodec.Decode(v5, ".bmp");
    Check(unprofiled.Png.SequenceEqual(picture.Png), "BMP ignores linked color profile");

    // GIF89a, two frames: the first is a single red pixel, the next one is blue.
    var gif = new byte[] {
      71, 73, 70, 56, 57, 97, 1, 0, 1, 0, 128, 0, 0, 255, 0, 0, 0, 0, 255,
      33, 249, 4, 0, 5, 0, 0, 0, 44, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 68, 1, 0,
      33, 249, 4, 0, 5, 0, 0, 0, 44, 0, 0, 0, 0, 1, 0, 1, 0, 0, 2, 2, 76, 1, 0, 59
    };
    var still = ImageFileCodec.Decode(gif, ".gif");
    CheckSafePng(still.Png);
    Check(Pixels(ImageCodec.Decode(still.Png)).SequenceEqual(new byte[] { 0, 0, 255, 255 }),
      "GIF first frame only");
    Invalid(() => ImageFileCodec.Decode(gif.Take(40).ToArray(), ".gif"), "truncated GIF frame");
    Invalid(() => ImageFileCodec.Decode(gif.Take(42).ToArray(), ".gif"), "missing GIF trailer");
    gif[22] = 1;
    Check(Pixels(ImageCodec.Decode(ImageFileCodec.Decode(gif, ".gif").Png))[3] == 0,
      "GIF first frame preserves transparent color index");
    gif[22] = 0;
    gif[6] = 3;
    gif[28] = 1;
    var offset = ImageFileCodec.Decode(gif, ".GIF");
    Check(offset.Width == 3 && Pixels(ImageCodec.Decode(offset.Png))[6] == 255,
      "GIF image offset on its logical canvas");
    gif[32] = 3;
    Invalid(() => ImageFileCodec.Decode(gif, ".gif"), "GIF frame crosses canvas");
    gif[7] = 255;
    Invalid(() => ImageFileCodec.Decode(gif, ".gif"), "oversized GIF logical screen");

    // Four grayscale quadrants make all eight camera orientations distinguishable.
    byte[][] corners = {
      new byte[] { 0, 255, 64, 192 }, new byte[] { 255, 0, 192, 64 },
      new byte[] { 192, 64, 255, 0 }, new byte[] { 64, 192, 0, 255 },
      new byte[] { 0, 64, 255, 192 }, new byte[] { 64, 0, 192, 255 },
      new byte[] { 192, 255, 64, 0 }, new byte[] { 255, 192, 0, 64 }
    };
    var pixels = new byte[32 * 16 * 4];
    for (int y = 0; y < 16; ++y)
    for (int x = 0; x < 32; ++x)
    {
      int i = (y * 32 + x) * 4;
      pixels[i] = pixels[i + 1] = pixels[i + 2] = corners[0][y / 8 * 2 + x / 16];
      pixels[i + 3] = 255;
    }
    var encoder = new JpegBitmapEncoder();
    encoder.Frames.Add(BitmapFrame.Create(ImageCodec.CreatePixels(32, 16, pixels)));
    using var encoded = new MemoryStream();
    encoder.Save(encoded);
    var jpeg = encoded.ToArray();
    var regular = ImageFileCodec.Decode(jpeg, ".jfif");
    Check(regular.Width == 32 && regular.Height == 16, "JPEG without EXIF");
    for (byte orientation = 1; orientation <= 8; ++orientation)
    {
      byte[] app1 = { 255, 225, 0, 34, 69, 120, 105, 102, 0, 0, 73, 73, 42, 0, 8, 0, 0, 0,
        1, 0, 18, 1, 3, 0, 1, 0, 0, 0, orientation, 0, 0, 0, 0, 0, 0, 0 };
      byte[] camera = jpeg.Take(2).Concat(app1).Concat(jpeg.Skip(2)).ToArray();
      var photo = ImageFileCodec.Decode(camera, orientation == 2 ? ".JpEg" : ".jpg");
      CheckSafePng(photo.Png);
      Check(photo.Width == (orientation <= 4 ? 32 : 16) && photo.Height == (orientation <= 4 ? 16 : 32),
        "JPEG orientation dimensions " + orientation);
      foreach (byte[] image in new[] { photo.Png, photo.Thumbnail })
      {
        byte[] values = Pixels(ImageCodec.Decode(image));
        int stride = photo.Width * 4;
        int[] positions = { 0, stride - 4, values.Length - stride, values.Length - 4 };
        for (int k = 0; k < 4; ++k)
          Check(Math.Abs(values[positions[k]] - corners[orientation - 1][k]) <= 10,
            "JPEG orientation " + orientation + " corner " + k);
      }
    }
    Invalid(() => ImageFileCodec.Decode(jpeg.Take(jpeg.Length - 2).ToArray(), ".jpg"), "missing JPEG end");
    Invalid(() => ImageFileCodec.Decode(jpeg, ".bmp"), "JPEG disguised as bitmap");
    byte[] oversized = { 255, 216, 255, 192, 0, 11, 8, 255, 255, 255, 255, 1, 1, 17, 0 };
    try { ImageFileCodec.Decode(oversized, ".jpeg"); }
    catch (ImageCodec.ImageLimitException) { _checks++; return; }
    throw new Exception("Oversized JPEG not rejected at frame header");
  }
}
