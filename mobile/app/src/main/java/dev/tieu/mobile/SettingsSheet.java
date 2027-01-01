package dev.tieu.mobile;

import android.app.AlertDialog;
import android.content.pm.PackageManager;
import android.view.View;
import android.widget.Button;
import android.widget.LinearLayout;
import android.widget.ScrollView;
import android.widget.Switch;
import android.widget.TextView;
import java.io.ByteArrayOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import rikka.shizuku.Shizuku;

final class SettingsSheet {
  private static int nextRequest = 308;
  private int requestId;
  private long requestSession;
  private boolean previouslyEnabled;
  private final android.os.Handler main = new android.os.Handler(android.os.Looper.getMainLooper());
  private final Runnable expired = this::permissionExpired;
  private final MainActivity owner;
  private final Ui ui;
  private final Sync sync;
  private final TrialSheet trial;
  private AlertDialog panel, prompt;
  private LinearLayout fresh, linked, options;
  private TextView status, access, receiveHint, codeHint;
  private Switch automatic, receiving, codes;
  private Button toggle, forget, retry, statistics;
  private boolean requesting;
  private final Shizuku.OnRequestPermissionResultListener permission = this::permissionResult;

  SettingsSheet(MainActivity owner, Ui ui, Sync sync) {
    this.owner = owner;
    this.ui = ui;
    this.sync = sync;
    trial = new TrialSheet(owner, ui, sync);
  }

  void show() {
    close();
    var scroll = new ScrollView(owner);
    var list = ui.box(false);
    ui.pad(list, 22, 10);
    scroll.addView(list);
    var summary = ui.box(true);
    status = ui.label("", 15, ui.ink, true);
    Ui.grow(summary, status);
    statistics = ui.action("运行统计", false, v -> trial.show());
    statistics.setBackground(ui.touch(0, 10, false));
    statistics.setTextSize(14);
    statistics.setMaxWidth(ui.dp(112));
    summary.addView(statistics);
    ui.put(list, summary, 0);
    fresh = ui.box(false);
    ui.put(fresh, ui.action("扫码配对", true, v -> {
      close();
      owner.scan();
    }), 12);
    ui.put(fresh, ui.action("手动输入", false, v -> {
      close();
      owner.manual();
    }), 10);
    ui.put(list, fresh, 0);

    linked = ui.box(false);
    toggle = ui.action("", false, v -> {
      endRequest();
      if (sync.state().running) sync.stop();
      else owner.startSync();
    });
    ui.put(linked, toggle, 12);
    options = ui.box(false);
    automatic = option("后台自动读取");
    automatic.setOnClickListener(v -> {
      endRequest();
      boolean enabled = sync.state().automatic;
      automatic.setChecked(enabled);
      if (enabled) sync.setAutomatic(false);
      else explainAccess();
    });
    options.addView(automatic);
    access = ui.label("", 13, ui.dim, false);
    options.addView(access);
    retry = ui.action("重试读取", false, v -> {
      if (sync.state().reader == ReaderRecovery.Phase.DENIED) explainAccess();
      else requestAccess();
    });
    ui.put(options, retry, 8);
    receiving = option("自动更新手机剪贴板");
    receiving.setOnClickListener(v -> {
      boolean enabled = sync.state().receiving;
      receiving.setChecked(enabled);
      if (enabled) sync.setReceiving(false);
      else ask("允许更新手机剪贴板？", "电脑新复制的文字可覆盖手机剪贴板中的图片和富文本。锁屏时收到的文字先存入历史，解锁后更新最后一条。"
          + "短暂断线后自动重连，只补写最近 30 秒内的最后一条。手机有更新的复制时保留手机内容。", "允许更新", false,
          () -> { if (sync.state().watching) sync.setReceiving(true); });
    });
    ui.put(options, receiving, 6);
    receiveHint = ui.label("", 13, ui.dim, false);
    options.addView(receiveHint);
    codes = option("同步验证码");
    codes.setOnClickListener(v -> {
      Sync.State state = sync.state();
      codes.setChecked(state.codes);
      if (state.codes) {
        sync.setCodes(false);
      } else {
        long session = sync.sessionId();
        ask("允许同步验证码？",
            "仅处理你复制的文字，不读取短信。短数字和含验证码的整段原文会存入两端历史，离线时等待补发。"
            + "电脑若开启自动更新，还可能替换电脑剪贴板。"
            + "\n\n请确认两端均由你使用。关闭会取消待发验证码，已发送的无法撤回，历史需分别删除。",
            "允许同步", true, () -> {
              if (session != sync.sessionId() || !sync.setCodes(true))
                owner.toast("请重新连接支持验证码的电脑端后再试");
            });
      }
    });
    ui.put(options, codes, 6);
    codeHint = ui.label("", 13, ui.dim, false);
    options.addView(codeHint);
    ui.put(options, ui.action("同步已有历史", false, v -> ask("同步已有历史？",
        "将手机贴友中最近 500 条符合条件的记录发给配对电脑。请先检查是否含隐私信息。不会更新当前剪贴板。",
        "加入队列", false, sync::includeHistory)), 16);
    ui.put(linked, options, 10);
    forget = ui.action("解除配对", false, v -> ask("移除这台电脑？",
        "停止同步并移除手机上的配对信息、待发队列和运行统计。两端已有历史将保留。也请在电脑上解除配对。",
        "移除", true, sync::forget));
    forget.setTextColor(ui.warn);
    ui.put(linked, forget, 10);
    ui.put(list, linked, 0);
    ui.put(list, ui.label("本机数据", 15, ui.ink, true), 24);
    ui.put(list, ui.label("最多保留 500 条文字。仅与配对电脑传输。系统标记的敏感内容和识别出的密码、密钥会被过滤。", 13, ui.dim, false), 6);
    var clear = ui.action("清空手机历史", false, v -> ask("清空手机历史？",
        "本机贴友历史及待发送的记录将永久删除，电脑历史和系统剪贴板不受影响。", "清空", true, sync::clear));
    clear.setTextColor(ui.warn);
    ui.put(list, clear, 10);
    var legal = ui.action("贴友 " + BuildConfig.VERSION_NAME + "  ·  开源许可", false, v -> legal());
    legal.setBackground(ui.touch(0, 12, false));
    legal.setTextColor(ui.dim);
    legal.setTextSize(13);
    ui.put(list, legal, 12);
    panel = ui.protect(new AlertDialog.Builder(owner).setTitle("同步设置")
        .setView(scroll).setPositiveButton("完成", null).create());
    panel.setOnDismissListener(d -> { if (panel == d) close(); });
    panel.show();
    render(sync.state());
  }

  private Switch option(String title) {
    Switch sw = new Switch(owner);
    sw.setText(title);
    sw.setTextSize(15);
    sw.setTextColor(ui.ink);
    sw.setSwitchPadding(ui.dp(8));
    sw.setMinHeight(ui.dp(50));
    return sw;
  }

  void render(Sync.State s) {
    if (panel == null) return;
    if (s.paired) trial.render();
    else trial.close();
    if (requesting && !currentRequest()) endRequest();
    String last = s.lastSync == 0 ? "" : "\n最近收发  " + Ui.localTime(s.lastSync);
    String summary = s.message + (s.pending > 0 ? "  ·  待发 " + s.pending : "") + last;
    status.setText(summary);
    statistics.setVisibility(s.paired ? View.VISIBLE : View.GONE);
    fresh.setVisibility(s.paired || s.busy ? View.GONE : View.VISIBLE);
    linked.setVisibility(s.paired || s.busy ? View.VISIBLE : View.GONE);
    options.setVisibility(s.paired ? View.VISIBLE : View.GONE);
    toggle.setText(s.running ? "暂停同步" : s.busy ? "重新连接" : "继续同步");
    forget.setText(s.busy ? "取消配对" : "解除配对");
    automatic.setChecked(s.automatic);
    receiving.setChecked(s.receiving);
    receiving.setEnabled(s.receiving || s.watching);
    receiving.setAlpha(receiving.isEnabled() ? 1 : .56f);
    receiveHint.setText(s.receipt == Receipt.NONE
        ? "最后复制优先，可覆盖图片和富文本。解锁后更新最后一条，自动重连只补写 30 秒内的最后一条。"
        : "最近电脑来件 · " + s.receipt.label
        + (s.receiving ? "\n解锁后更新最后一条，重连限 30 秒内。" : "\n开启后可覆盖图片和富文本。"));
    codes.setChecked(s.codes);
    codes.setEnabled(!s.changingCodes && (s.codes || (s.connected && !s.legacyDesktop)));
    codes.setAlpha(codes.isEnabled() ? 1 : .56f);
    codeHint.setTextColor(s.revokeFailed ? ui.warn : ui.dim);
    codeHint.setText(s.changingCodes ? "正在保存设置…"
        : s.revokeFailed ? "关闭失败，同步已暂停。请检查存储空间，再次关闭此开关。"
        : s.legacyDesktop ? "电脑版本不支持，验证码不会发送。请更新电脑端。"
        : !s.codes && !s.connected ? "连接支持此功能的电脑后可开启。"
        : s.codes ? "按原文保存到两端历史。关闭后取消待发验证码。"
        : "已过滤 4 至 8 位数字及含验证码的文字。");
    access.setTextColor(s.reader.blocked() ? ui.warn : ui.dim);
    access.setText(switch (s.reader) {
      case ACTIVE -> "正在读取新复制的文字。处理敏感内容前请暂停。";
      case STARTING -> "正在检查授权并启动读取。";
      case RETRY -> "正在恢复读取。中断期间复制的内容需手动发送。";
      case MANAGER -> "请先启动 Shizuku，贴友会尝试恢复。也可手动发送。";
      case DENIED -> "授权已失效。请重新授权，或继续手动发送。";
      case UNSUPPORTED -> "需要非 Root 的 Shizuku 13 或更新版，可先手动发送。";
      case EXHAUSTED -> "读取多次中断。请检查贴友的「允许后台活动」，再重试。";
      case OFF -> !s.automatic ? "需要 Shizuku 授权。关闭时可手动发送剪贴板。"
          : s.running ? "正在准备读取。" : "同步已暂停，后台读取已停止。";
    });
    retry.setText(s.reader == ReaderRecovery.Phase.DENIED ? "重新授权" : "重试读取");
    retry.setVisibility(s.reader.blocked() ? View.VISIBLE : View.GONE);
  }

  private void ask(String title, String message, String action, boolean warn, Runnable yes) {
    if (prompt != null) prompt.dismiss();
    prompt = ui.protect(new AlertDialog.Builder(owner).setTitle(title).setMessage(message)
        .setNegativeButton("取消", null).setPositiveButton(action, (d, which) -> yes.run()).create());
    prompt.show();
    if (warn) prompt.getButton(AlertDialog.BUTTON_POSITIVE).setTextColor(ui.warn);
  }

  private void explainAccess() {
    ask("允许后台自动读取？", "这项实验功能需要非 Root 的 Shizuku 服务，授权范围较广。系统省电或后台时限可能中断同步。\n\n新复制的文字会自动保存并发往电脑，离线时保存在手机，重连后补发。敏感内容可能漏判，复制密码等内容前请先暂停。", "继续", false, this::requestAccess);
  }

  private void requestAccess() {
    if (!sync.state().paired || requesting) return;
    requestSession = sync.sessionId();
    previouslyEnabled = sync.state().automatic;
    requesting = true;
    int request = requestId = ++nextRequest;
    main.postDelayed(expired, 60000);
    ClipboardAccess.checkGrant(failure -> {
      if (!requesting || request != requestId) return;
      if (!currentRequest() || !owner.canPrompt()) {
        endRequest();
        return;
      }
      if (failure == ClipboardAccess.Failure.DENIED) {
        requestPermission();
        return;
      }
      endRequest();
      if (failure == null) sync.setAutomatic(true);
      else if (failure == ClipboardAccess.Failure.MANAGER) owner.toast("请先启动 Shizuku 服务");
      else if (failure == ClipboardAccess.Failure.UNSUPPORTED)
        owner.toast("需要非 Root 的 Shizuku 13 或更新版");
      else owner.toast("暂时无法验证授权，可手动发送");
    });
  }

  private void requestPermission() {
    try {
      if (Shizuku.shouldShowRequestPermissionRationale()) {
        endRequest();
        owner.toast("请在 Shizuku 中允许贴友访问");
      } else {
        Shizuku.addRequestPermissionResultListener(permission);
        Shizuku.requestPermission(requestId);
      }
    } catch (RuntimeException unavailable) {
      endRequest();
      owner.toast("无法连接 Shizuku，可使用手动发送");
    }
  }

  private boolean currentRequest() {
    Sync.State state = sync.state();
    return panel != null && panel.isShowing() && state.paired && sync.sessionId() == requestSession
        && state.automatic == previouslyEnabled;
  }

  private void permissionResult(int request, int response) {
    if (request != requestId || !requesting) return;
    endRequest();
    if (!currentRequest()) return;
    if (response == PackageManager.PERMISSION_GRANTED) sync.setAutomatic(true);
    else owner.toast("未授权，可继续手动发送");
  }

  private void permissionExpired() {
    if (!requesting) return;
    endRequest();
    if (panel != null && panel.isShowing()) owner.toast("未收到授权结果，可重新尝试");
  }

  private void endRequest() {
    main.removeCallbacks(expired);
    if (requesting) Shizuku.removeRequestPermissionResultListener(permission);
    requesting = false;
  }

  private void legal() {
    try {
      var body = new ScrollView(owner);
      var notice = ui.label("TieU\n" + license("TieU-MIT") + "\nZXing core 3.5.3\nApache License 2.0\n\nShizuku API 13.1.5\n"
          + license("Shizuku-MIT") + "\nZXing\n" + license("ZXing-NOTICE") + "\n" + license("Apache-2.0"),
          13, ui.ink, false);
      ui.pad(notice, 22, 10);
      body.addView(notice);
      prompt = ui.protect(new AlertDialog.Builder(owner).setTitle("开源许可").setView(body)
          .setPositiveButton("关闭", null).create());
      prompt.show();
    } catch (IOException unavailable) { owner.toast("无法读取开源许可"); }
  }

  private String license(String file) throws IOException {
    try (var source = owner.getAssets().open("legal/" + file + ".txt")) {
      var out = new ByteArrayOutputStream();
      byte[] bytes = new byte[4096];
      for (int read; (read = source.read(bytes)) != -1; ) out.write(bytes, 0, read);
      return new String(out.toByteArray(), StandardCharsets.UTF_8);
    }
  }

  void close() {
    endRequest();
    trial.close();
    if (prompt != null) prompt.dismiss();
    if (panel != null) panel.dismiss();
    prompt = panel = null;
  }
}
