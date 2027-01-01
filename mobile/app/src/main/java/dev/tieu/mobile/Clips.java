package dev.tieu.mobile;

import android.app.KeyguardManager;
import android.content.ClipData;
import android.content.ClipDescription;
import android.content.ClipboardManager;
import android.content.Context;
import android.os.PersistableBundle;
import android.os.PowerManager;

/** Never dereference content URIs, intents, HTML or remote resources. */
final class Clips {
  private static final String OWN = "dev.tieu.mobile.LOCAL";
  private static final String SYNC_WRITE = "dev.tieu.mobile.SYNC_WRITE";

  static boolean interactive(Context context) {
    KeyguardManager lock = context.getSystemService(KeyguardManager.class);
    PowerManager power = context.getSystemService(PowerManager.class);
    return lock != null && power != null && power.isInteractive()
        && !lock.isKeyguardLocked() && !lock.isDeviceLocked();
  }

  static boolean allowed(ClipDescription description, boolean manual) {
    // Android's newHtmlText may advertise only text/html. read() still
    // requires Item.getText(), never converts markup or dereferences a URI.
    if (description == null || !(description.hasMimeType(ClipDescription.MIMETYPE_TEXT_PLAIN)
        || description.hasMimeType(ClipDescription.MIMETYPE_TEXT_HTML))) return false;
    PersistableBundle extras = description.getExtras();
    if (extras == null) return true;
    // The literal works on pre-33 builds too. Reused history has its own loop guard.
    if (extras.getBoolean("android.content.extra.IS_SENSITIVE", false)) return false;
    return manual || (!extras.getBoolean(OWN, false)
        && !extras.getBoolean("android.content.extra.IS_REMOTE_DEVICE", false));
  }

  static String read(ClipboardManager manager, boolean manual, long expected) {
    return read(manager, manual, expected, false);
  }

  static String read(ClipboardManager manager, boolean manual, long expected, boolean codes) {
    ClipDescription description = manager.getPrimaryClipDescription();
    if (!allowed(description, manual) || (expected > 0 && description.getTimestamp() != expected)) return null;
    ClipData data = manager.getPrimaryClip();
    if (data == null || data.getItemCount() != 1 || !allowed(data.getDescription(), manual)
        || (expected > 0 && data.getDescription().getTimestamp() != expected)) return null;
    ClipData.Item item = data.getItemAt(0);
    if (item.getIntent() != null || item.getUri() != null) return null;
    CharSequence value = item.getText();
    if (value == null || value.length() > 16384) return null;
    String text = value.toString();
    return TextPolicy.allowLocal(text, codes) ? text : null;
  }

  // A null description must also pass hasPrimaryClip(). For an existing
  // image inspect only the MIME metadata, never open its URI or load pixels.
  static boolean replaceable(ClipboardManager manager, ClipDescription description, boolean codes) {
    if (description == null) return !manager.hasPrimaryClip();
    if (description.getTimestamp() <= 0 || description.getMimeTypeCount() == 0) return false;
    PersistableBundle extras = description.getExtras();
    if (extras != null && extras.getBoolean("android.content.extra.IS_SENSITIVE", false)) return false;
    boolean text = false;
    for (int i = 0; i < description.getMimeTypeCount(); i++) {
      String type = description.getMimeType(i);
      if ("text/plain".equals(type) || "text/html".equals(type)) text = true;
      else if (type == null || !type.startsWith("image/")) return false;
    }
    if (!text) return true;
    // Also inspect the plain-text alternative of rich text for credentials.
    return read(manager, true, description.getTimestamp(), codes) != null;
  }

  static boolean sameVersion(ClipDescription before, ClipDescription current) {
    if (before == null || current == null) return before == current;
    PersistableBundle extras = current.getExtras();
    return before.getTimestamp() == current.getTimestamp()
        && (extras == null || !extras.getBoolean("android.content.extra.IS_SENSITIVE", false));
  }

  static boolean isWrite(ClipDescription description, String tag) {
    return tag != null && description != null && description.getExtras() != null
        && tag.equals(description.getExtras().getString(SYNC_WRITE));
  }

  static void write(ClipboardManager manager, String text) {
    write(manager, text, null);
  }

  static void write(ClipboardManager manager, String text, String tag) {
    ClipData data = ClipData.newPlainText("贴友", text);
    PersistableBundle extras = new PersistableBundle();
    extras.putBoolean(OWN, true);
    if (tag != null) extras.putString(SYNC_WRITE, tag);
    if (TextPolicy.classify(text) == TextPolicy.Kind.CODE)
      extras.putBoolean("android.content.extra.IS_SENSITIVE", true);
    data.getDescription().setExtras(extras);
    manager.setPrimaryClip(data);
  }
}
