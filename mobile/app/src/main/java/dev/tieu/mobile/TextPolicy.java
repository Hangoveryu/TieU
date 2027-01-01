package dev.tieu.mobile;

import java.nio.charset.StandardCharsets;
import java.util.regex.Pattern;

/** Shared by manual sends, the opt-in reader, history export and network imports. */
final class TextPolicy {
  private static final int LIMIT = 16384;
  private static final String LABEL = "(?:验证码|动态码|一次性密码|校验码|安全码|登录代码|"
      + "verification code|one[ -]time (?:code|password)|\\botp\\b)";
  private static final String GROUPED = "\\p{Nd}{3}[ -]\\p{Nd}{3}";
  private static final String NUMBER = "(?:\\p{Nd}{4,9}|" + GROUPED + ")";
  private static final String GAP = "[\\s\\S]{0,24}?";
  private static final Pattern MESSAGE = Pattern.compile(
      LABEL + GAP + NUMBER + "|(?<!\\p{Nd})" + NUMBER + "(?!\\p{Nd})" + GAP + LABEL,
      Pattern.CASE_INSENSITIVE | Pattern.UNICODE_CASE);
  private static final Pattern SECRET = Pattern.compile(
      "tieu://pair/|(?:password|passwd|密码|口令|(?:access|refresh|api)[_ -]?token|\\btoken|(?:api|private)[_ -]?key|secret)"
      + "[\"']?\\s*[:=：]\\s*\\S"
      + "|(?:proxy-)?authorization[\"']?\\s*[:=：]\\s*[\"']?(?:bearer|basic)\\s+\\S"
      + "|-----BEGIN [A-Z0-9 ]*PRIVATE KEY-----|(?:^|\\s)(?:gh[pousr]_|github_pat_|sk-(?:proj-)?|AKIA)[A-Za-z0-9_\\-]{16,}"
      + "|(?:^|[\\s:\"'])(?:Bearer\\s+|eyJ[A-Za-z0-9_-]{8,}\\.)[A-Za-z0-9._-]{12,}",
      Pattern.CASE_INSENSITIVE | Pattern.UNICODE_CASE);
  private static final Pattern CODE = Pattern.compile("\\p{Nd}{4,8}|" + GROUPED);

  private TextPolicy() {}

  enum Kind { BLOCKED, TEXT, CODE }

  static boolean allow(String text) { return classify(text) == Kind.TEXT; }

  static boolean allowLocal(String text, boolean codes) {
    Kind kind = classify(text);
    return kind == Kind.TEXT || codes && kind == Kind.CODE;
  }

  static Kind classify(String text) {
    if (text == null || text.length() > LIMIT || text.indexOf('\0') >= 0) return Kind.BLOCKED;
    int start = 0, end = text.length();
    while (start < end && blank(text.charAt(start))) start++;
    while (end > start && blank(text.charAt(end - 1))) end--;
    // A mixed message must never qualify solely because its first match is a code.
    if (end <= start || !StandardCharsets.UTF_8.newEncoder().canEncode(text)
        || text.getBytes(StandardCharsets.UTF_8).length > LIMIT || SECRET.matcher(text).find())
      return Kind.BLOCKED;
    return CODE.matcher(text).region(start, end).matches() || MESSAGE.matcher(text).find()
        ? Kind.CODE : Kind.TEXT;
  }

  private static boolean blank(char c) {
    // Match the Windows peer's Unicode whitespace rejection, including NEL and NBSP.
    return Character.isWhitespace(c) || Character.isSpaceChar(c) || c == '\u0085';
  }
}
