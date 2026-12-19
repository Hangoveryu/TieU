using System;
using System.Collections.Generic;
using System.Text;

namespace TieU.Desktop.Views;

internal static class PreviewText
{
  private static readonly char[] LineEnds = { '\r', '\n' };

  internal static string RemoveBlankLines(string text) =>
    Rewrite(text, line => !string.IsNullOrWhiteSpace(line));

  internal static string DistinctLines(string text) =>
    Rewrite(text, new HashSet<string>(StringComparer.Ordinal).Add);

  internal static string JoinLines(string text) =>
    Rewrite(text, line => !string.IsNullOrWhiteSpace(line), singleLine: true);

  // 不把 LF 改为更长的 CRLF，也避免为含大量空行的长文创建整份拆分数组。
  private static string Rewrite(string text, Func<string, bool> keep, bool singleLine = false)
  {
    var output = new StringBuilder(text.Length);
    int previousEnd = -1, previousBreak = 0;
    for (int start = 0; start < text.Length;)
    {
      int end = text.IndexOfAny(LineEnds, start);
      if (end < 0) end = text.Length;
      string line = text.Substring(start, end - start);
      start = end + 1;
      if (start < text.Length && text[end] == '\r' && text[start] == '\n') ++start;
      if (!keep(line)) continue;
      if (previousEnd >= 0)
      {
        if (singleLine) output.Append(' ');
        else output.Append(text, previousEnd, previousBreak);
      }
      output.Append(singleLine ? line.Trim() : line);
      previousEnd = end;
      previousBreak = start - end;
    }
    return output.ToString();
  }
}
