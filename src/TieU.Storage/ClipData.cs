using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace TieU.Storage;

internal static class ClipData
{
  internal const int MaxText = 1_048_576;
  internal const int MaxPng = 32 * 1024 * 1024;
  internal const int MaxThumb = 512 * 1024;
  internal const long MaxDate = 253402300799999L;
  internal static readonly UTF8Encoding Utf8 = new(false, true);

  internal static void Validate(string value, int maxLength, bool allowEmpty = false)
  {
    if (value == null || (!allowEmpty && value.Length == 0) || value.Length > maxLength || value.IndexOf('\0') >= 0)
      throw new ArgumentException("内容为空、超长或包含无效字符。");
    try { Utf8.GetByteCount(value); }
    catch (EncoderFallbackException) { throw new ArgumentException("文字编码无效。"); }
  }

  // GetString 可能将错误字节替换成 U+FFFD，使一条原本有效的排除规则失效。
  internal static string StoredSetting(byte[] bytes, bool key = false)
  {
    int limit = key ? 128 : 4096;
    if (bytes.Length > limit * 3) throw new InvalidDataException("设置内容过长。");
    try
    {
      string value = Utf8.GetString(bytes);
      Validate(value, limit, allowEmpty: !key);
      return value;
    }
    catch (ArgumentException) { throw new InvalidDataException("设置内容或编码无效。"); }
  }

  internal static string Source(string value)
  {
    if (string.IsNullOrWhiteSpace(value)) return "";
    int start = Math.Max(value.LastIndexOf('/'), value.LastIndexOf('\\')) + 1;
    string name = value.Substring(start).Trim();
    if (name.Length > 160) name = name.Substring(0, char.IsHighSurrogate(name[159]) ? 159 : 160).TrimEnd();
    while (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4).TrimEnd();
    if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.Any(char.IsControl) || name == "." || name == "..") return "";
    Validate(name, 160, true);
    return name;
  }

  internal static ClipItem Text(string text, string source, long createdAt)
  {
    Validate(text, MaxText);
    return new ClipItem
    {
      Kind = IsLink(text) ? ClipKind.Link : ClipKind.Text,
      Text = text,
      ByteCount = Utf8.GetByteCount(text),
      Source = Source(source),
      CreatedAt = Date(createdAt)
    };
  }

  internal static bool IsLink(string text)
  {
    string candidate = text.Trim();
    return candidate.Length <= 65519 &&
      (candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
      candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) &&
      !candidate.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\') &&
      Uri.TryCreate(candidate, UriKind.Absolute, out Uri? uri) && !string.IsNullOrEmpty(uri.Host);
  }

  internal static ClipItem Image(ImagePayload image, string source, long createdAt)
  {
    if (image == null) throw new ArgumentNullException(nameof(image));
    CheckPng(image.Png, false, image.Width, image.Height);
    CheckPng(image.Thumbnail, true);
    return new ClipItem
    {
      Kind = ClipKind.Image,
      Png = image.Png,
      Thumbnail = image.Thumbnail,
      Width = image.Width,
      Height = image.Height,
      ByteCount = image.Png.Length,
      Source = Source(source),
      CreatedAt = Date(createdAt)
    };
  }

  static long Date(long time) => time >= 0 && time <= MaxDate
    ? time : throw new ArgumentOutOfRangeException(nameof(time));

  internal static byte[] Digest(ClipItem item) => Hash(item.Png ?? Utf8.GetBytes(item.Text!));

  internal static byte[] Hash(byte[] bytes)
  {
    using var sha = new SHA256Cng();
    return sha.ComputeHash(bytes);
  }

  internal static int BigEndian(byte[] b, int p) =>
    (b[p] << 24) | (b[p + 1] << 16) | (b[p + 2] << 8) | b[p + 3];

  // 原图另有整份 SHA-256。缩略图没有单独摘要，备份和删除快照还要检查 PNG 自带的 CRC。
  static readonly uint[] ThumbCrc = CreateCrcTable();

  static uint[] CreateCrcTable()
  {
    var table = new uint[256];
    for (uint i = 0; i < table.Length; i++)
    {
      uint value = i;
      for (int bit = 0; bit < 8; bit++) value = (value >> 1) ^ ((value & 1) == 1 ? 0xedb88320u : 0u);
      table[i] = value;
    }
    return table;
  }

  internal static void CheckStoredThumbnail(byte[] thumb)
  {
    CheckPng(thumb, true);
    for (int pos = 8; pos < thumb.Length;)
    {
      int end = pos + 8 + BigEndian(thumb, pos);
      uint crc = uint.MaxValue;
      for (int j = pos + 4; j < end; j++) crc = ThumbCrc[(byte)(crc ^ thumb[j])] ^ (crc >> 8);
      if (~crc != unchecked((uint)BigEndian(thumb, end))) throw new InvalidDataException("缩略图校验失败。");
      pos = end + 4;
    }
  }

  // 先在解码前验证声明尺寸和分块边界。导入时另由受限解码器校验像素并重建缩略图。
  internal static void CheckPng(byte[] bytes, bool thumb, int? width = null, int? height = null)
  {
    int side = thumb ? 256 : 16384;
    if (bytes == null || bytes.Length < 57 || bytes.Length > (thumb ? MaxThumb : MaxPng)
      || BigEndian(bytes, 0) != unchecked((int)0x89504e47) || BigEndian(bytes, 4) != 0x0d0a1a0a
      || BigEndian(bytes, 8) != 13 || BigEndian(bytes, 12) != 0x49484452)
      throw new InvalidDataException("PNG 格式或长度无效。");
    int w = BigEndian(bytes, 16);
    int h = BigEndian(bytes, 20);
    if (w < 1 || h < 1 || w > side || h > side || (long)w * h > 16_777_216
      || (width.HasValue && width != w) || (height.HasValue && height != h))
      throw new InvalidDataException("PNG 尺寸无效。");
    bool data = false;
    for (int p = 33; p <= bytes.Length - 12;)
    {
      int length = BigEndian(bytes, p);
      int kind = BigEndian(bytes, p + 4);
      if (length < 0 || length > bytes.Length - p - 12 || kind == 0x49484452) break;
      if (kind == 0x49444154 && length > 0) data = true;
      if (kind == 0x49454e44)
      {
        if (data && length == 0 && p + 12 == bytes.Length) return;
        break;
      }
      p += 12 + length;
    }
    throw new InvalidDataException("PNG 数据不完整。");
  }
}
