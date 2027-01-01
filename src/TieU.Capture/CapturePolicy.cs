using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace TieU.Capture;

/// <summary>A snapshot is shared with the clipboard reader. Replacing it invalidates pending work.</summary>
public sealed class CapturePolicy
{
  private static readonly HashSet<string> PrivateApps = new(StringComparer.OrdinalIgnoreCase)
  {
    "1Password", "1Password-BrowserSupport", "KeePass", "KeePassXC", "KeeWeb",
    "Bitwarden", "Dashlane", "Enpass", "NordPass", "Proton Pass", "RoboForm", "KeeperPasswordManager"
  };

  private const string CodeLabel =
    @"(?:验证码|动态码|一次性密码|校验码|安全码|登录代码|verification code|one[ -]time (?:code|password)|\botp\b)";
  private const string CodeDigits = @"(?:\d{4,9}|\d{3}[ -]\d{3})";
  private static readonly Regex Verification = new(
    CodeLabel + @"[\s\S]{0,24}?" + CodeDigits + @"|(?<!\d)" + CodeDigits + @"(?!\d)[\s\S]{0,24}?" + CodeLabel,
    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(40));

  private static readonly Regex Secret = new(
    @"(?:password|passwd|密码|口令|(?:access|refresh|api)[_ -]?token|\btoken|(?:api|private)[_ -]?key|secret)" +
    @"[""']?\s*[:=：]\s*\S+" +
    @"|(?:proxy-)?authorization[""']?\s*[:=：]\s*[""']?(?:bearer|basic)\s+\S+" +
    @"|-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----|(?:^|\s)(?:gh[pousr]_|github_pat_|sk-(?:proj-)?|AKIA)[A-Za-z0-9_\-]{16,}" +
    @"|(?:^|[\s:""'])(?:Bearer\s+|eyJ[A-Za-z0-9_-]{8,}\.)[A-Za-z0-9._-]{12,}",
    RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(40));

  private readonly HashSet<string> _excluded;
  public bool Paused { get; }
  public bool ProtectSecrets { get; }
  public bool RememberSource { get; }
  public bool CaptureImages { get; }
  public bool CaptureImageFiles { get; }

  public CapturePolicy(bool paused = false, bool protectSecrets = true, bool rememberSource = true,
    bool captureImages = true, string excluded = "", bool captureImageFiles = true)
  {
    Paused = paused;
    ProtectSecrets = protectSecrets;
    RememberSource = rememberSource;
    CaptureImages = captureImages;
    CaptureImageFiles = captureImages && captureImageFiles;
    _excluded = new HashSet<string>(ParseExclusions(excluded), StringComparer.OrdinalIgnoreCase);
  }

  public static string[] ParseExclusions(string input)
  {
    if (input == null || input.Length > 4096)
      throw new ArgumentException("排除名单过长");
    var names = input.Split(new[] { ',', ';', '\n', '\r', '，', '；' }, StringSplitOptions.RemoveEmptyEntries)
      .Select(x => x.Trim()).Where(x => x.Length > 0).Select(NormalizeName)
      .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    if (names.Any(x => x.Length == 0) || names.Length > 128)
      throw new ArgumentException("请填写程序名，例如 notepad.exe。最多 128 个，不含路径或通配符。");
    return names;
  }

  internal static string NormalizeName(string name)
  {
    if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
      name = name.Substring(0, name.Length - 4);
    if (name.Length > 160 || name == "." || name == ".." || name.Any(char.IsControl) ||
        name.IndexOfAny(new[] { '\\', '/', ':', '|', '?', '*', '"', '<', '>' }) != -1)
      return string.Empty;
    return name;
  }

  internal bool Blocks(string owner, string foreground)
  {
    // The active editor may have changed while the clipboard was locked. When a user has
    // explicitly excluded sources, an unrelated foreground window cannot vouch for an unknown owner.
    if (Paused || (_excluded.Count != 0 && owner.Length == 0))
      return true;
    return _excluded.Contains(owner) || _excluded.Contains(foreground) ||
      (ProtectSecrets && (PrivateApps.Contains(owner) || PrivateApps.Contains(foreground)));
  }

  internal bool IsSensitive(string text)
  {
    if (text.IndexOf("tieu://pair/", StringComparison.OrdinalIgnoreCase) >= 0) return true;
    if (!ProtectSecrets) return false;
    if (text.Length <= 64)
    {
      var code = text.Trim();
      if (code.Length is 6 or 8 && code.All(char.IsDigit)) return true;
    }
    // This is a conservative hint for short secrets. Scanning long documents as credentials
    // would block ordinary articles containing a password example and delay the reader.
    if (text.Length > 4096)
      return text.IndexOf("PRIVATE KEY-----", StringComparison.Ordinal) >= 0;
    return !MatchesKind(text, verificationCode: false, includeShortNumbers: false);
  }

  // The phone's opt-in applies only to a marked code, never to other credentials
  // in the same text. Local capture keeps its own narrower rule for pure numbers.
  internal static bool MatchesKind(string text, bool verificationCode, bool includeShortNumbers = true)
  {
    if (text.IndexOf("tieu://pair/", StringComparison.OrdinalIgnoreCase) >= 0) return false;
    try
    {
      if (Secret.IsMatch(text)) return false;
      string trimmed = text.Trim();
      bool code = includeShortNumbers && trimmed.Length is >= 4 and <= 8 && trimmed.All(char.IsDigit);
      if (!code && trimmed.Length == 7 && trimmed[3] is ' ' or '-')
        code = trimmed.Take(3).All(char.IsDigit) && trimmed.Skip(4).All(char.IsDigit);
      return verificationCode == (code || Verification.IsMatch(text));
    }
    catch (RegexMatchTimeoutException) { return false; }
  }
}
