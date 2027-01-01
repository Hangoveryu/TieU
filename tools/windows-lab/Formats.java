package dev.tieu.mobile;

import android.app.Activity;
import android.content.ClipData;
import android.content.ClipDescription;
import android.content.ClipboardManager;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.os.PersistableBundle;
import android.widget.TextView;

/** Built only by phone_formats.py, outside both production source trees. */
public final class Formats extends Activity {
  private boolean started;
  private int passed;
  private ClipboardManager clipboard;
  private TextView report;

  @Override public void onCreate(Bundle state) {
    super.onCreate(state);
    report = new TextView(this);
    setContentView(report);
  }

  @Override public void onWindowFocusChanged(boolean focused) {
    super.onWindowFocusChanged(focused);
    if (!focused || started || !"ranchu".equals(Build.HARDWARE)) return;
    started = true;
    clipboard = getSystemService(ClipboardManager.class);
    try {
      clipboard.clearPrimaryClip();
      check(accept(false));
      Uri fixture = Uri.parse("android.resource://android/drawable/ic_menu_help");
      clipboard.setPrimaryClip(new ClipData("picture", new String[]{"image/png"}, new ClipData.Item(fixture)));
      check(accept(false));
      // Android can advertise only text/html while still including the
      // explicit plain text. Never derive that text from the markup.
      clipboard.setPrimaryClip(ClipData.newHtmlText("rich", "Synthetic", "<b>Other</b>"));
      check(accept(false) && "Synthetic".equals(Clips.read(clipboard, true, 0)));
      clipboard.setPrimaryClip(ClipData.newHtmlText("rich", "password=sample", "<b>Other</b>"));
      check(!accept(true));
      clipboard.setPrimaryClip(ClipData.newPlainText("code", "123456"));
      check(!accept(false) && accept(true));
      ClipData marked = ClipData.newPlainText("sensitive", "Synthetic");
      PersistableBundle flags = new PersistableBundle();
      flags.putBoolean("android.content.extra.IS_SENSITIVE", true);
      marked.getDescription().setExtras(flags);
      clipboard.setPrimaryClip(marked);
      check(!accept(true));
      clipboard.setPrimaryClip(ClipData.newRawUri("file", fixture));
      check(!accept(true));
      String tag = "synthetic-write";
      Clips.write(clipboard, "Synthetic", tag);
      ClipDescription before = clipboard.getPrimaryClipDescription();
      check(Clips.isWrite(before, tag) && !Clips.isWrite(before, "other")
          && !Clips.allowed(before, false) && accept(false));
      clipboard.clearPrimaryClip();
      check(!Clips.sameVersion(before, clipboard.getPrimaryClipDescription()));
      report.setText("Formats PASS " + passed);
    } catch (RuntimeException | AssertionError problem) {
      report.setText("Formats FAIL " + passed);
    }
  }

  private boolean accept(boolean codes) {
    return Clips.replaceable(clipboard, clipboard.getPrimaryClipDescription(), codes);
  }

  private void check(boolean condition) {
    if (!condition) throw new AssertionError();
    passed++;
  }
}
