package dev.tieu.mobile;

import static org.junit.Assert.*;
import org.junit.Test;

public class TextPolicyTest {
  @Test public void onlyOptedInLocalCopiesCanIncludeCodes() {
    for (String value : new String[]{" 001234 ", "４５６７", "【示例】验证码：123456，请勿转发",
        "OTP 123-456", "one time code 0987", "安全码\n1290", "verification code: 625314"}) {
      assertEquals(TextPolicy.Kind.CODE, TextPolicy.classify(value));
      assertFalse(TextPolicy.allow(value));
      assertFalse(TextPolicy.allowLocal(value, false));
      assertTrue(TextPolicy.allowLocal(value, true));
    }
    assertEquals(TextPolicy.Kind.TEXT, TextPolicy.classify("第 1 页"));
    assertFalse(TextPolicy.allowLocal(null, true));
    assertFalse(TextPolicy.allowLocal("验证码 001123\u0000", true));
    assertFalse(TextPolicy.allowLocal("验证码 463829" + "字".repeat(5460), true));
  }

  @Test public void mixedSecretsRemainBlockedRegardlessOfOrder() {
    for (String secret : new String[]{"密码：示例", "password=demo", "api_key:sample", "tieu://pair/1/demo",
        "Authorization: Basic example", "-----BEGIN RSA PRIVATE KEY-----", "refresh_token=demo"}) {
      assertFalse(TextPolicy.allowLocal("验证码 012345\n" + secret, true));
      assertFalse(TextPolicy.allowLocal(secret + "\nOTP 123456", true));
    }
  }

  @Test public void rejectCodesInBothDirections() {
    for (String value : new String[]{"1234", "05678", " 123456\n", "１２３４", "1234567", "12345678",
        "验证码 123-456", "登录代码为 1111", "OTP code 457113", "verification code 582015"}) {
      assertFalse(TextPolicy.allow(value));
    }
    assertTrue(TextPolicy.allow("任务第 1234 项"));
  }

  @Test public void groupedAndNumberFirstCodesUseTheSameConsentAndSecretChecks() {
    for (String text : new String[]{"123456 是你的验证码", "123456 is your verification code",
        " 123-456 ", "\t123 456\n", "１２３ ４５６", "123 456 is your OTP", "123-456，您的登录代码",
        "123456" + "字".repeat(24) + "动态码"}) {
      assertEquals(TextPolicy.Kind.CODE, TextPolicy.classify(text));
      assertFalse(TextPolicy.allow(text));
      assertTrue(TextPolicy.allowLocal(text, true));
      assertEquals(TextPolicy.Kind.BLOCKED, TextPolicy.classify(text + "\npassword: example"));
    }
    for (String text : new String[]{"2027-01-01", "2026/12/31", "2027 年 1 月 1 日",
        "https://example.invalid/item/123-456", "https://example.invalid/?id=123456",
        "123456" + "字".repeat(25) + "动态码", "1234567890123456 is your OTP"}) {
      assertEquals(TextPolicy.Kind.TEXT, TextPolicy.classify(text));
    }
  }

  @Test public void tokenFieldsInLinksAndMessagesStayPrivate() {
    for (String value : new String[]{"https://example.invalid/?token=sample",
        "https://example.invalid/a#Token=example", "token: demo", "{\"token\":\"example\"}"}) {
      assertEquals(TextPolicy.Kind.BLOCKED, TextPolicy.classify(value));
      assertFalse(TextPolicy.allowLocal(value, true));
    }
    assertTrue(TextPolicy.allow("https://example.invalid/docs/token"));
    assertTrue(TextPolicy.allow("https://example.invalid/?notatoken=1"));
  }

  @Test public void rejectCredentialsInLongDocumentsToo() {
    for (String value : new String[]{"password=sample", "API_key: hello", "密码：示例", "tieu://pair/1/demo",
        "authorization: Bearer hello", "-----BEGIN EC PRIVATE KEY-----", "access_token='sample'"}) {
      assertFalse(TextPolicy.allow("x".repeat(8000) + "\n" + value));
    }
    assertTrue(TextPolicy.allow("https://example.test/贴友?q=资料"));
    assertTrue(TextPolicy.allow("项目\n  制表符\t和表情🌦️"));
  }

  @Test public void useStrictUtf8ByteLengthAndRejectMalformedText() {
    assertFalse(TextPolicy.allow(null));
    assertFalse(TextPolicy.allow("  \r\n"));
    assertFalse(TextPolicy.allow("\u3000\u0085\u00a0"));
    assertFalse(TextPolicy.allow("\u3000123456\u00a0"));
    assertFalse(TextPolicy.allow("x\0y"));
    assertFalse(TextPolicy.allow("x\uD800"));
    assertTrue(TextPolicy.allow("字".repeat(5461) + "x"));
    assertFalse(TextPolicy.allow("字".repeat(5461) + "xy"));
    assertTrue(TextPolicy.allow("x".repeat(16384)));
    assertFalse(TextPolicy.allow("x".repeat(16385)));
  }
}
