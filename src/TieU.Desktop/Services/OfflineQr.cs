using System;
using System.Text;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace TieU.Desktop.Services;

/// <summary>QR Code Model 2, error correction M. A single UTF-8 byte segment, no file or network I/O.</summary>
internal static class OfflineQr
{
  // Keep the symbol readable in a compact panel, even for a sequence of Chinese characters.
  public const int MaxBytes = 512;
  private const int PixelsPerModule = 6;
  private static readonly UTF8Encoding Utf8 = new(false, true);

  // ISO/IEC 18004, level M data codewords, number of blocks and parity codewords per block.
  // Index is the symbol version. Version 18 leaves room for the largest payload plus its header.
  private static readonly (int Data, int Blocks, int Parity)[] Layout =
  {
    default, (16, 1, 10), (28, 1, 16), (44, 1, 26), (64, 2, 18),
    (86, 2, 24), (108, 4, 16), (124, 4, 18), (154, 4, 22), (182, 5, 22),
    (216, 5, 26), (254, 5, 30), (290, 8, 22), (334, 9, 22), (365, 9, 24),
    (415, 10, 24), (453, 10, 28), (507, 11, 28), (563, 13, 26)
  };

  public static BitmapSource? Create(string text)
  {
    if (string.IsNullOrEmpty(text) || text.Length > MaxBytes) return null;
    byte[] bytes;
    try { bytes = Utf8.GetBytes(text); }
    catch (EncoderFallbackException) { return null; }
    if (bytes.Length > MaxBytes) return null;

    int version = 1;
    while (bytes.Length + (version < 10 ? 3 : 4) > Layout[version].Data) version++;
    var (capacity, blocks, parity) = Layout[version];
    var data = new byte[capacity];
    // ECI (0111, assignment 26) + byte mode (0100) leave the character count byte-aligned.
    data[0] = 0x71;
    data[1] = 0xa4;
    int offset = 2;
    if (version >= 10) data[offset++] = (byte)(bytes.Length >> 8);
    data[offset++] = (byte)bytes.Length;
    bytes.CopyTo(data, offset);
    // The zero-initialized byte after the payload supplies the terminator and alignment bits, if room.
    int pad = offset + bytes.Length + 1;
    for (int i = pad; i < data.Length; i++) data[i] = (byte)((i - pad) % 2 == 0 ? 0xec : 0x11);

    return new Symbol(version).Render(Interleave(data, blocks, parity));
  }

  // Keep each module an integer number of physical pixels at the current monitor DPI.
  public static double DisplaySize(BitmapSource image, double availableDip, double scale)
  {
    int modules = image.PixelWidth / PixelsPerModule;
    double pixels = Math.Max(1, Math.Floor(availableDip * scale / modules));
    return pixels * modules / scale;
  }

  // Multiplication in the QR Reed-Solomon field, reducing x^8 by x^8 + x^4 + x^3 + x^2 + 1.
  private static byte Product(int a, int b)
  {
    int result = 0;
    while (b != 0)
    {
      if ((b & 1) != 0) result ^= a;
      b >>= 1;
      a <<= 1;
      if (a >= 256) a ^= 0x11d;
    }
    return (byte)result;
  }

  private static byte[] Interleave(byte[] data, int blocks, int parity)
  {
    // Construct the monic generator, highest coefficient first.
    var divisor = new byte[parity + 1];
    divisor[0] = 1;
    byte root = 1;
    for (int degree = 1; degree <= parity; degree++)
    {
      for (int i = degree; i > 0; i--) divisor[i] ^= Product(divisor[i - 1], root);
      root = Product(root, 2);
    }

    int shortSize = data.Length / blocks;
    int shortCount = blocks - data.Length % blocks;
    var result = new byte[data.Length + parity * blocks];
    int offset = 0;
    for (int b = 0; b < blocks; b++)
    {
      int count = b < shortCount ? shortSize : shortSize + 1;
      var work = new byte[count + parity];
      Array.Copy(data, offset, work, 0, count);
      for (int i = 0; i < count; i++)
      {
        // Only the longer blocks contribute a byte to the final data column.
        int target = i * blocks + b - (i == shortSize ? shortCount : 0);
        result[target] = data[offset++];
        byte factor = work[i];
        for (int j = 1; j <= parity; j++) work[i + j] ^= Product(divisor[j], factor);
      }
      for (int i = 0; i < parity; i++) result[data.Length + i * blocks + b] = work[count + i];
    }
    return result;
  }

  private sealed class Symbol
  {
    private readonly int _size;
    private readonly bool[,] _reserved;
    private readonly bool[,] _dark;

    public Symbol(int version)
    {
      _size = 17 + version * 4;
      _reserved = new bool[_size, _size];
      _dark = new bool[_size, _size];
      for (int i = 8; i < _size - 8; i++)
      {
        Mark(i, 6, i % 2 == 0);
        Mark(6, i, i % 2 == 0);
      }
      Target(3, 3, 3);
      Target(_size - 4, 3, 3);
      Target(3, _size - 4, 3);
      if (version > 1)
      {
        // Alignment centres start at 6. The other positions are evenly spaced from the far edge.
        int last = 1 + version / 7;
        int spacing = 2 * (int)Math.Ceiling((_size - 13) / (2.0 * last));
        int Center(int i) => i == 0 ? 6 : _size - 7 - (last - i) * spacing;
        for (int x = 0; x <= last; x++)
          for (int y = 0; y <= last; y++)
            if ((x > 0 && y > 0) || (x > 0 && x < last) || (y > 0 && y < last))
              Target(Center(x), Center(y), 2);
      }
      if (version >= 7)
      {
        int code = WithCheckBits(version, 12, 0x1f25);
        for (int i = 0; i < 18; i++)
        {
          int x = _size - 11 + i % 3, y = i / 3;
          Mark(x, y, (code & (1 << i)) != 0);
          Mark(y, x, _dark[x, y]);
        }
      }
      Format(0);
      Mark(8, _size - 8, true);
    }

    private void Mark(int x, int y, bool dark)
    {
      _reserved[x, y] = true;
      _dark[x, y] = dark;
    }

    private void Target(int x, int y, int radius)
    {
      int extent = radius == 3 ? 4 : 2; // Finder patterns include a one-module white separator.
      for (int dx = -extent; dx <= extent; dx++)
        for (int dy = -extent; dy <= extent; dy++)
        {
          if (x + dx < 0 || y + dy < 0 || x + dx >= _size || y + dy >= _size) continue;
          int ring = Math.Max(Math.Abs(dx), Math.Abs(dy));
          Mark(x + dx, y + dy, ring == radius || ring < radius - 1);
        }
    }

    private static int WithCheckBits(int value, int bits, int polynomial)
    {
      int remainder = value << bits;
      for (int i = 5; i >= 0; i--)
        if ((remainder & (1 << (bits + i))) != 0) remainder ^= polynomial << i;
      return (value << bits) | remainder;
    }

    private void Format(int mask)
    {
      // M has level bits 00. The same 15 format bits are written in two separate locations.
      int code = WithCheckBits(mask, 10, 0x537) ^ 0x5412;
      for (int i = 0; i < 15; i++)
      {
        bool dark = (code & (1 << i)) != 0;
        if (i < 8) Mark(8, i < 6 ? i : i + 1, dark);
        else Mark(i == 8 ? 7 : 14 - i, 8, dark);
        if (i < 8) Mark(_size - 1 - i, 8, dark);
        else Mark(8, _size - 15 + i, dark);
      }
    }

    public BitmapSource Render(byte[] stream)
    {
      // Fill vertical pairs from the bottom right. Column 6 contains the timing pattern.
      bool upward = true;
      int bit = 0;
      for (int right = _size - 1; right > 0; right -= 2)
      {
        if (right == 6) right--;
        for (int row = 0; row < _size; row++)
        {
          int y = upward ? _size - 1 - row : row;
          for (int x = right; x >= right - 1; x--)
          {
            if (_reserved[x, y]) continue;
            _dark[x, y] = bit < stream.Length * 8 && (stream[bit / 8] & (128 >> (bit % 8))) != 0;
            bit++;
          }
        }
        upward = !upward;
      }
      if (bit / 8 != stream.Length) throw new InvalidOperationException("QR layout mismatch");

      int lowest = int.MaxValue, best = 0;
      for (int mask = 0; mask < 8; mask++)
      {
        Format(mask);
        ApplyMask(mask);
        int score = Penalty();
        if (score < lowest) { lowest = score; best = mask; }
        ApplyMask(mask);
      }
      Format(best);
      ApplyMask(best);
      return Rasterize();
    }

    private void ApplyMask(int mask)
    {
      for (int x = 0; x < _size; x++)
        for (int y = 0; y < _size; y++)
        {
          if (_reserved[x, y]) continue;
          _dark[x, y] ^= mask switch
          {
            0 => (x + y) % 2 == 0,
            1 => y % 2 == 0,
            2 => x % 3 == 0,
            3 => (x + y) % 3 == 0,
            4 => (x / 3 + y / 2) % 2 == 0,
            5 => x * y % 6 == 0,
            6 => (x * y % 2 + x * y % 3) % 2 == 0,
            _ => ((x + y) % 2 + x * y % 3) % 2 == 0
          };
        }
    }

    private int Penalty()
    {
      int score = 0, dark = 0;
      for (int x = 0; x < _size; x++)
      {
        score += LinePenalty(x, true) + LinePenalty(x, false);
        for (int y = 0; y < _size; y++)
        {
          bool color = _dark[x, y];
          if (color) dark++;
          if (x > 0 && y > 0 && _dark[x - 1, y] == color && _dark[x, y - 1] == color &&
              _dark[x - 1, y - 1] == color) score += 3;
        }
      }
      int area = _size * _size;
      return score + 10 * (Math.Abs(20 * dark - 10 * area) / area);
    }

    private int LinePenalty(int index, bool horizontal)
    {
      int pattern = 0, run = 0, score = 0;
      bool previous = false;
      for (int i = 0; i < _size + 4; i++)
      {
        bool color = i < _size && (horizontal ? _dark[i, index] : _dark[index, i]);
        // Eleven modules spanning a finder-like pattern and four whites, including the quiet zone.
        pattern = ((pattern << 1) | (color ? 1 : 0)) & 0x7ff;
        if (pattern is 0x5d0 or 0x05d) score += 40;
        if (i >= _size) continue;
        run = color == previous ? run + 1 : 1;
        if (run >= 5) score += run == 5 ? 3 : 1;
        previous = color;
      }
      return score;
    }

    private BitmapSource Rasterize()
    {
      const int scale = PixelsPerModule, margin = 4;
      int edge = (_size + margin * 2) * scale;
      var pixels = new byte[edge * edge];
      for (int y = 0; y < edge; y++)
        for (int x = 0; x < edge; x++)
        {
          int col = x / scale - margin, row = y / scale - margin;
          bool black = col >= 0 && row >= 0 && col < _size && row < _size && _dark[col, row];
          pixels[y * edge + x] = black ? (byte)0 : (byte)255;
        }
      var bitmap = BitmapSource.Create(edge, edge, 96, 96, PixelFormats.Gray8, null, pixels, edge);
      bitmap.Freeze();
      return bitmap;
    }
  }
}
