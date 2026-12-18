using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace TieU.Capture;

internal static class ImageFileDrop
{
  internal const int MaxBytes = 96 * 1024;
  private const int MaxCount = 10, MaxPathChars = 4096;
  private static readonly UnicodeEncoding Unicode = new(false, false, true);
  private static readonly char[] Forbidden = { '/', ':', '*', '?', '"', '<', '>', '|' };
  private static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    { ".png", ".jpg", ".jpeg", ".jfif", ".bmp", ".gif" };

  // Parse the copied DROPFILES block, never a text path or an HTML link. Reject a
  // mixed selection before doing I/O, and never guess an ANSI owner's code page.
  internal static string[] Parse(byte[] block)
  {
    if (block.Length < 20 || block.Length > MaxBytes || BitConverter.ToInt32(block, 16) == 0)
      return Array.Empty<string>();
    int offset = BitConverter.ToInt32(block, 0);
    if (offset < 20 || offset >= block.Length || (offset & 1) != 0) return Array.Empty<string>();
    var paths = new List<string>();
    for (int i = offset; i + 1 < block.Length; i += 2)
    {
      if (block[i] != 0 || block[i + 1] != 0) continue;
      if (i == offset) return paths.ToArray(); // second NUL, ignore allocation padding
      if (paths.Count == MaxCount || i - offset > MaxPathChars * 2) return Array.Empty<string>();
      string path;
      try { path = Unicode.GetString(block, offset, i - offset); }
      catch (DecoderFallbackException) { return Array.Empty<string>(); }
      if (!IsImagePath(path)) return Array.Empty<string>();
      paths.Add(path);
      offset = i + 2;
    }
    return Array.Empty<string>();
  }

  private static bool IsImagePath(string path)
  {
    // Check syntax without resolving a user-controlled name through the filesystem.
    if (path.Length < 4 || path[0] is not (>= 'A' and <= 'Z' or >= 'a' and <= 'z') ||
        path[1] != ':' || path[2] != '\\' || path.IndexOfAny(Forbidden, 3) >= 0 || path.Any(char.IsControl))
      return false;
    int dot = path.LastIndexOf('.');
    if (dot < 3 || !Extensions.Contains(path.Substring(dot))) return false;
    foreach (string part in path.Substring(3).Split('\\'))
    {
      if (part.Length is 0 or > 255 || part[part.Length - 1] is '.' or ' ') return false;
      int end = part.IndexOf('.');
      string name = (end < 0 ? part : part.Substring(0, end)).TrimEnd(' ').ToUpperInvariant();
      if (name is "NUL" or "CON" or "PRN" or "AUX" or "CONIN$" or "CONOUT$" ||
          (name.Length == 4 && name.Substring(0, 3) is "COM" or "LPT" && "0123456789¹²³".Contains(name[3])))
        return false;
    }
    return true;
  }
}
