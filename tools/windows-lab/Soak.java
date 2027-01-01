package dev.tieu.mobile;

import android.app.Activity;
import android.content.ClipData;
import android.content.ClipboardManager;
import android.content.Intent;
import android.os.Build;
import android.os.Bundle;
import android.view.WindowManager;
import android.widget.EditText;
import java.io.FileDescriptor;
import java.io.PrintWriter;

/** Foreground fixture for an isolated emulator. No permissions, storage or network. */
public final class Soak extends Activity implements ClipboardManager.OnPrimaryClipChangedListener {
  private ClipboardManager clipboard;
  private EditText field;
  private int pasted, sent;
  private boolean failed, ready;

  @Override protected void onCreate(Bundle state) {
    super.onCreate(state);
    if (!"ranchu".equals(Build.HARDWARE) || !"dev.tieu.avdformats".equals(getPackageName())) {
      finish();
      return;
    }
    getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON |
        WindowManager.LayoutParams.FLAG_SECURE);
    field = new EditText(this);
    field.setShowSoftInputOnFocus(false);
    setContentView(field);
    field.requestFocus();
    clipboard = getSystemService(ClipboardManager.class);
  }

  @Override public void onWindowFocusChanged(boolean focused) {
    super.onWindowFocusChanged(focused);
    if (clipboard == null || focused == ready) return;
    ready = focused;
    if (focused) clipboard.addPrimaryClipChangedListener(this);
    else clipboard.removePrimaryClipChangedListener(this);
  }

  @Override protected void onNewIntent(Intent intent) {
    super.onNewIntent(intent);
    int next = intent.getIntExtra("next", 0);
    if (!ready || failed || next != pasted || next != sent + 1 || next > 100) {
      failed = true;
      return;
    }
    sent = next;
    clipboard.setPrimaryClip(ClipData.newPlainText("fixture", "LabPhone" + sent));
  }

  @Override public void onPrimaryClipChanged() {
    if (!ready || failed || sent != pasted) return;
    // Ignore duplicate notifications for our own write. Check the result of
    // one actual paste, then immediately remove the synthetic input.
    ClipData clip = clipboard.getPrimaryClip();
    if (clip == null || clip.getItemCount() != 1 ||
        ("LabPhone" + sent).contentEquals(String.valueOf(clip.getItemAt(0).getText()))) return;
    if (!field.onTextContextMenuItem(android.R.id.paste) ||
        !("LabDesk" + (sent + 1)).contentEquals(field.getText())) failed = true;
    else pasted++;
    field.setText("");
  }

  @Override public void dump(String prefix, FileDescriptor fd, PrintWriter out, String[] args) {
    // Test control channel. No clipboard data, label or timestamps.
    out.println("TIEU_LAB_RESULT " + (failed ? "fail" : ready ? "ready" : "idle")
        + " " + pasted + " " + sent);
  }
}
