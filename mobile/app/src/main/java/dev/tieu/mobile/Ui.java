package dev.tieu.mobile;

import android.app.Activity;
import android.app.Dialog;
import android.content.res.Configuration;
import android.graphics.Typeface;
import android.graphics.drawable.GradientDrawable;
import android.graphics.drawable.RippleDrawable;
import android.os.Build;
import android.view.Gravity;
import android.view.View;
import android.view.ViewGroup;
import android.view.Window;
import android.view.WindowInsets;
import android.view.WindowManager;
import android.widget.Button;
import android.widget.ImageButton;
import android.widget.LinearLayout;
import android.widget.TextView;
import java.time.LocalDate;
import java.time.Instant;
import java.time.ZoneId;
import java.time.format.DateTimeFormatter;
import java.util.Locale;

/** Platform widgets with one small palette for both system appearance modes. */
final class Ui {
  private static final DateTimeFormatter TODAY = DateTimeFormatter.ofPattern("HH:mm", Locale.CHINA);
  private static final DateTimeFormatter THIS_YEAR = DateTimeFormatter.ofPattern("M月d日  HH:mm", Locale.CHINA);
  private static final DateTimeFormatter OLDER = DateTimeFormatter.ofPattern("yyyy年M月d日  HH:mm", Locale.CHINA);
  final Activity owner;
  final boolean dark;
  final int paper, panel, ink, dim, line, blue, tint, green, warn;
  static final int FILL = ViewGroup.LayoutParams.MATCH_PARENT, FIT = ViewGroup.LayoutParams.WRAP_CONTENT;

  Ui(Activity owner) {
    this.owner = owner;
    dark = (owner.getResources().getConfiguration().uiMode & Configuration.UI_MODE_NIGHT_MASK)
        == Configuration.UI_MODE_NIGHT_YES;
    paper = dark ? 0xff10151d : 0xfff3f6fb;
    panel = dark ? 0xff1d2531 : 0xffffffff;
    ink = dark ? 0xfff0f5ff : 0xff17283f;
    dim = dark ? 0xffaabbd1 : 0xff566980;
    line = dark ? 0xff334152 : 0xffdae3f0;
    blue = dark ? 0xff91beff : 0xff155ecc;
    tint = dark ? 0xff223655 : 0xffe5efff;
    green = dark ? 0xff61deba : 0xff00785d;
    warn = dark ? 0xffff978d : 0xffb43227;
    secure(owner.getWindow());
  }

  private static void secure(Window window) {
    // The instrumented APK is built separately and must never unlock capture on an actual phone.
    if (!BuildConfig.UI_TEST || !"ranchu".equals(Build.HARDWARE)
        || !Build.PRODUCT.startsWith("sdk_gphone")) {
      window.addFlags(WindowManager.LayoutParams.FLAG_SECURE);
    }
    window.getDecorView().setImportantForAutofill(View.IMPORTANT_FOR_AUTOFILL_NO_EXCLUDE_DESCENDANTS);
    if (Build.VERSION.SDK_INT >= 30)
      window.getDecorView().setImportantForContentCapture(View.IMPORTANT_FOR_CONTENT_CAPTURE_NO_EXCLUDE_DESCENDANTS);
  }

  <T extends Dialog> T protect(T dialog) {
    if (dialog.getWindow() != null) secure(dialog.getWindow());
    return dialog;
  }

  void content(View root) {
    owner.setContentView(root);
    if (Build.VERSION.SDK_INT >= 30) {
      owner.getWindow().setDecorFitsSystemWindows(false);
      root.setOnApplyWindowInsetsListener((view, insets) -> {
        var p = insets.getInsets(WindowInsets.Type.systemBars() | WindowInsets.Type.displayCutout()
            | WindowInsets.Type.ime());
        view.setPadding(p.left, p.top, p.right, p.bottom);
        return WindowInsets.CONSUMED;
      });
      root.requestApplyInsets();
    }
  }

  int dp(int value) {
    return Math.round(value * owner.getResources().getDisplayMetrics().density);
  }

  static String localTime(long timestamp) {
    ZoneId zone = ZoneId.systemDefault();
    var time = Instant.ofEpochMilli(timestamp).atZone(zone);
    LocalDate today = LocalDate.now(zone);
    return time.format(today.equals(time.toLocalDate()) ? TODAY
        : today.getYear() == time.getYear() ? THIS_YEAR : OLDER);
  }

  LinearLayout box(boolean horizontal) {
    var v = new LinearLayout(owner);
    v.setOrientation(horizontal ? LinearLayout.HORIZONTAL : LinearLayout.VERTICAL);
    if (horizontal) v.setGravity(Gravity.CENTER_VERTICAL);
    return v;
  }

  void pad(View view, int x, int y) { view.setPadding(dp(x), dp(y), dp(x), dp(y)); }

  void put(LinearLayout parent, View child, int top) {
    var layout = new LinearLayout.LayoutParams(FILL, FIT);
    layout.topMargin = dp(top);
    parent.addView(child, layout);
  }

  static void grow(LinearLayout parent, View child) {
    boolean row = parent.getOrientation() == LinearLayout.HORIZONTAL;
    parent.addView(child, new LinearLayout.LayoutParams(row ? 0 : FILL, row ? FIT : 0, 1));
  }

  GradientDrawable shape(int color, int corner, boolean border) {
    GradientDrawable shape = new GradientDrawable();
    shape.setColor(color);
    shape.setCornerRadius(dp(corner));
    if (border) shape.setStroke(dp(1), line);
    return shape;
  }

  RippleDrawable touch(int color, int corner, boolean border) {
    return new RippleDrawable(android.content.res.ColorStateList.valueOf(0x331e79fc),
        shape(color, corner, border), shape(0xffffffff, corner, false));
  }

  TextView label(CharSequence value, int sp, int color, boolean strong) {
    TextView text = new TextView(owner);
    text.setText(value);
    text.setTextSize(sp);
    text.setTextColor(color);
    if (strong) text.setTypeface(Typeface.create("sans-serif-medium", Typeface.NORMAL));
    text.setLineSpacing(dp(2), 1);
    return text;
  }

  Button action(String title, boolean primary, View.OnClickListener listener) {
    Button b = new Button(owner);
    b.setAllCaps(false);
    b.setText(title);
    b.setTextSize(15);
    b.setTextColor(primary ? 0xffffffff : blue);
    b.setLetterSpacing(0);
    b.setStateListAnimator(null);
    b.setElevation(0);
    b.setBackground(touch(primary ? 0xff155ecc : tint, 12, false));
    b.setMinHeight(dp(48));
    b.setMinWidth(0);
    pad(b, 12, 8);
    b.setOnClickListener(listener);
    return b;
  }

  ImageButton icon(int resource, String label, View.OnClickListener listener) {
    ImageButton button = new ImageButton(owner);
    button.setImageResource(resource);
    button.setColorFilter(dim);
    button.setBackground(touch(0, 24, false));
    button.setMinimumWidth(dp(48));
    button.setMinimumHeight(dp(48));
    button.setContentDescription(label);
    button.setOnClickListener(listener);
    return button;
  }
}
