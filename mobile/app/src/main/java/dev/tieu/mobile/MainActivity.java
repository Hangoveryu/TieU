package dev.tieu.mobile;

import android.Manifest;
import android.app.Activity;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.os.Build;
import android.os.Bundle;
import android.os.SystemClock;
import android.view.Gravity;
import android.view.View;
import android.widget.Button;
import android.widget.FrameLayout;
import android.widget.ImageView;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.TextView;
import android.widget.Toast;

/** No clipboard read on launch, resume, search, or pairing. */
public final class MainActivity extends Activity {
  private static final int CAMERA = 91, SCAN = 92, NOTIFY = 93;
  private final Runnable refresh = this::render;
  private Sync sync;
  private Ui ui;
  private Pairing pairing;
  private Timeline timeline;
  private SettingsSheet settings;
  private View welcome, home, connection;
  private TextView status, detail, introIssue;
  private Button toggle, send;
  private boolean local;
  private boolean resumed;
  private String pendingCopy;
  private long copyUntil;
  private long renderedRevision = -1;

  @Override protected void onCreate(Bundle saved) {
    super.onCreate(saved);
    ui = new Ui(this);
    pairing = new Pairing(this, ui);
    sync = Sync.get(this);
    local = getPreferences(MODE_PRIVATE).getBoolean("local", false);
    settings = new SettingsSheet(this, ui, sync);
    var surface = new FrameLayout(this);
    surface.setBackgroundColor(ui.paper);
    var content = ui.box(false);
    content.setPadding(ui.dp(16), ui.dp(6), ui.dp(16), 0);
    int width = Math.min(ui.dp(600), getResources().getDisplayMetrics().widthPixels);
    surface.addView(content, new FrameLayout.LayoutParams(width, Ui.FILL, Gravity.CENTER_HORIZONTAL));
    var header = ui.box(true);
    var logo = new ImageView(this);
    logo.setImageResource(R.drawable.tieu);
    header.addView(logo, ui.dp(34), ui.dp(34));
    var title = ui.label("贴友", 23, ui.ink, true);
    ui.pad(title, 9, 0);
    Ui.grow(header, title);
    header.addView(ui.icon(R.drawable.ic_settings, "同步设置", v -> settings.show()));
    ui.put(content, header, 0);
    welcome = welcome();
    Ui.grow(content, welcome);
    home = history();
    Ui.grow(content, home);
    ui.content(surface);
    // Search focus belongs to an explicit tap, never to initial layout or a connection change.
    header.setFocusableInTouchMode(true);
    header.requestFocus();
  }

  private View welcome() {
    ScrollView scroll = new ScrollView(this);
    scroll.setFillViewport(true);
    var body = ui.box(false);
    body.setGravity(Gravity.CENTER);
    ui.pad(body, 10, 28);
    scroll.addView(body);
    var image = new ImageView(this);
    image.setImageResource(R.drawable.ic_pair);
    body.addView(image, ui.dp(180), ui.dp(104));
    var title = ui.label("连接电脑", 26, ui.ink, true);
    title.setGravity(Gravity.CENTER);
    ui.put(body, title, 24);
    var subtitle = ui.label("手机和电脑连接同一局域网\n在电脑端「设置 → 同步」生成配对码", 16, ui.dim, false);
    subtitle.setGravity(Gravity.CENTER);
    subtitle.setLineSpacing(ui.dp(5), 1);
    ui.put(body, subtitle, 10);
    introIssue = ui.label("", 14, ui.warn, false);
    introIssue.setGravity(Gravity.CENTER);
    ui.put(body, introIssue, 12);
    ui.put(body, ui.action("扫码配对", true, v -> scan()), 26);
    ui.put(body, ui.action("手动输入", false, v -> pairing.manual()), 12);
    var skip = ui.action("先在手机上使用", false, v -> {
      saveLocalChoice();
      render();
    });
    skip.setBackground(ui.touch(0, 12, false));
    skip.setTextColor(ui.dim);
    ui.put(body, skip, 10);
    return scroll;
  }

  private View history() {
    var body = ui.box(false);
    var top = ui.box(true);
    var lines = ui.box(false);
    connection = lines;
    lines.setMinimumHeight(ui.dp(48));
    lines.setGravity(Gravity.CENTER_VERTICAL);
    lines.setOnClickListener(v -> settings.show());
    lines.setPadding(0, 0, ui.dp(12), 0);
    status = ui.label("", 15, ui.ink, true);
    detail = ui.label("", 13, ui.dim, false);
    lines.addView(status);
    ui.put(lines, detail, 3);
    Ui.grow(top, lines);
    toggle = ui.action("", false, v -> {
      var s = sync.state();
      if (s.running) sync.stop();
      else if (s.paired || s.busy) startSync();
      else settings.show();
    });
    toggle.setMaxWidth(ui.dp(136));
    top.addView(toggle);
    ui.put(body, top, 8);
    timeline = new Timeline(this, ui, sync, body);
    send = ui.action("发送剪贴板", true, v -> toast(sync.sendClipboard(this)));
    var p = new LinearLayout.LayoutParams(Ui.FILL, Ui.FIT);
    p.topMargin = ui.dp(11);
    p.bottomMargin = ui.dp(12);
    body.addView(send, p);
    return body;
  }

  private void saveLocalChoice() {
    local = true;
    getPreferences(MODE_PRIVATE).edit().putBoolean("local", true).apply();
  }

  private void render() {
    var s = sync.state();
    boolean configured = s.paired || s.busy;
    boolean intro = !configured && !local;
    welcome.setVisibility(intro ? View.VISIBLE : View.GONE);
    home.setVisibility(intro ? View.GONE : View.VISIBLE);
    if (intro) {
      boolean issue = !s.message.equals("尚未配对") && !s.message.equals("正在读取本机记录");
      introIssue.setText(issue ? s.message : "");
      introIssue.setVisibility(issue ? View.VISIBLE : View.GONE);
    } else {
      status.setText(s.message);
      status.setTextColor(s.connected ? ui.green : ui.ink);
      boolean blocked = s.reader.blocked();
      String hint = ReaderRecovery.detail(s.reader, s.paired, s.running, s.pending);
      detail.setText(blocked ? hint + "  ›" : hint);
      detail.setTextColor(blocked ? ui.warn : ui.dim);
      connection.setClickable(blocked);
      connection.setFocusable(blocked);
      connection.setContentDescription(blocked ? s.message + "，" + hint + "，打开同步设置" : null);
      toggle.setText(s.running ? "暂停同步" : s.paired ? "继续同步" : s.busy ? "重新连接" : "配对电脑");
      send.setText(configured ? "发送剪贴板" : "保存剪贴板");
      if (renderedRevision != s.historyRevision) {
        renderedRevision = s.historyRevision;
        timeline.refresh();
      }
    }
    settings.render(s);
  }

  void scan() {
    if (checkSelfPermission(Manifest.permission.CAMERA) == PackageManager.PERMISSION_GRANTED) {
      startActivityForResult(new Intent(this, ScannerActivity.class), SCAN);
    } else {
      requestPermissions(new String[]{Manifest.permission.CAMERA}, CAMERA);
    }
  }

  void manual() { pairing.manual(); }

  void pair(String code, boolean includeHistory) {
    sync.pair(code, includeHistory);
    if (sync.state().busy) {
      saveLocalChoice();
      notifications();
    }
  }

  void startSync() {
    sync.start();
    notifications();
  }

  private void notifications() {
    if (Build.VERSION.SDK_INT >= 33 && checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS)
        != PackageManager.PERMISSION_GRANTED && !getPreferences(MODE_PRIVATE).getBoolean("asked", false)) {
      getPreferences(MODE_PRIVATE).edit().putBoolean("asked", true).apply();
      requestPermissions(new String[]{Manifest.permission.POST_NOTIFICATIONS}, NOTIFY);
    }
  }

  @Override public void onRequestPermissionsResult(int code, String[] permissions, int[] results) {
    super.onRequestPermissionsResult(code, permissions, results);
    if (code == CAMERA) {
      if (results.length > 0 && results[0] == PackageManager.PERMISSION_GRANTED) scan();
      else {
        toast("未允许相机，可手动输入配对串");
        pairing.manual();
      }
    }
  }

  @Override protected void onActivityResult(int request, int result, Intent data) {
    super.onActivityResult(request, result, data);
    if (request != SCAN) return;
    if (result == RESULT_OK && data != null) pairing.scanned(data);
    else if (result == RESULT_FIRST_USER) pairing.manual();
  }

  @Override protected void onStart() {
    super.onStart();
    renderedRevision = -1;
    sync.observe(refresh);
    render();
  }

  @Override protected void onResume() {
    super.onResume();
    resumed = true;
    sync.unlocked();
  }

  boolean canPrompt() { return resumed && !isFinishing() && !isDestroyed(); }

  @Override protected void onPause() {
    resumed = false;
    pendingCopy = null;
    super.onPause();
  }

  @Override protected void onStop() {
    sync.unobserve(refresh);
    pairing.close();
    timeline.stop();
    super.onStop();
  }

  @Override protected void onDestroy() {
    settings.close();
    super.onDestroy();
  }

  void copy(String text) { toast(sync.copy(this, text)); }

  void copyAfterDismiss(String text) {
    // A dialog owns focus until dismissal. A later resume must not execute an old copy.
    pendingCopy = text;
    copyUntil = SystemClock.elapsedRealtime() + 800;
  }

  @Override public void onWindowFocusChanged(boolean focused) {
    super.onWindowFocusChanged(focused);
    if (focused && pendingCopy != null) {
      String text = pendingCopy;
      pendingCopy = null;
      if (SystemClock.elapsedRealtime() <= copyUntil) copy(text);
    }
  }

  void toast(String value) { Toast.makeText(this, value, Toast.LENGTH_SHORT).show(); }
}
