using System;
using System.Security.Cryptography;
using System.Windows.Media;
using TieU.Desktop.Services;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  private static void OfflineQrTests()
  {
    Check(OfflineQr.Create("") == null && OfflineQr.Create("\ud800") == null,
      "QR rejects empty and malformed input without replacement");
    Check(OfflineQr.Create(new string('a', OfflineQr.MaxBytes + 1)) == null &&
      OfflineQr.Create(new string('汉', 171)) == null, "QR length cap is in UTF-8 bytes");

    // These exact pixel fixtures round-tripped through an independent ZXing-C++ 3.2.2 decoder.
    void Verify(string text, int version, string expected)
    {
      var image = OfflineQr.Create(text) ?? throw new InvalidOperationException("Missing QR image");
      int modules = version * 4 + 17 + 8;
      int side = image.PixelWidth;
      Check(image.IsFrozen && image.Format == PixelFormats.Gray8 && side == image.PixelHeight &&
        side == modules * 6, "QR frozen, square with four quiet modules on each side");
      var pixels = new byte[side * side];
      image.CopyPixels(pixels, side, 0);
      using var sha = SHA256.Create();
      string actual = BitConverter.ToString(sha.ComputeHash(pixels)).Replace("-", "");
      Check(expected.Equals(actual, StringComparison.OrdinalIgnoreCase), "QR pixel fixture version " + version);
      foreach (double dpi in new[] { 1, 1.25, 1.5, 1.75, 2 })
      {
        double edge = OfflineQr.DisplaySize(image, 300, dpi);
        double cell = edge * dpi / modules;
        Check(edge <= 300 && cell >= 3 && Math.Abs(cell - Math.Round(cell)) < 0.0001,
          "QR aligns to physical pixels at DPI scale " + dpi);
      }
    }

    Verify("TieU", 1, "264b19a220fbb0aade0a6c30bfcbcf1b8aaad05f24030b94c01c0da895e8d332");
    Verify("https://example.invalid/中文?q=贴友&v=1#🌙", 4,
      "52cddd1636c6aa2ac2c1389fcffb8921d9964bd5fb90add8d3601b4a81d8118d");
    Verify("中文混合 English\n👍👩‍🚀", 3,
      "d69b170ee2e23db84c5019a7ce321501287eab69d9e179c9b5929bee2ef8306c");
    var rockets = new System.Text.StringBuilder();
    for (int i = 0; i < 128; i++) rockets.Append("🚀");
    Verify(rockets.ToString(), 18, "fe27cdb74dee74a2223a7010b2e3dcb1bf04852314cbe7f8dafbc2b0f49550aa");
  }
}
