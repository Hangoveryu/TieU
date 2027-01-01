package dev.tieu.mobile;

import android.app.AlertDialog;
import android.view.View;
import android.widget.Button;
import android.widget.ScrollView;
import android.widget.TextView;

/** The seven-day paired report and the original local counters are independent opt-ins. */
final class TrialSheet {
  private final MainActivity owner;
  private final Ui ui;
  private final Sync sync;
  private AlertDialog panel, confirmation;
  private TextView runtime, reader, readingTime, network, connectionTime, endings, note;
  private TextView weekTitle, weekInfo;
  private Button weekAction;

  TrialSheet(MainActivity owner, Ui ui, Sync sync) {
    this.owner = owner;
    this.ui = ui;
    this.sync = sync;
  }

  void show() {
    if (panel != null) return;
    var scroll = new ScrollView(owner);
    var page = ui.box(false);
    ui.pad(page, 24, 10);
    scroll.addView(page);
    weekTitle = ui.label("", 16, ui.blue, true);
    weekInfo = ui.label("", 14, ui.dim, false);
    weekAction = ui.action("开始 7 天诊断", false, v -> confirmWeek());
    ui.put(page, weekTitle, 0);
    ui.put(page, weekInfo, 6);
    ui.put(page, weekAction, 10);
    ui.put(page, ui.label("本机累计统计", 15, ui.ink, true), 22);
    runtime = ui.label("", 16, ui.blue, true);
    reader = ui.label("", 15, ui.ink, true);
    readingTime = ui.label("", 13, ui.dim, false);
    network = ui.label("", 15, ui.ink, true);
    connectionTime = ui.label("", 13, ui.dim, false);
    endings = ui.label("", 14, ui.ink, false);
    note = ui.label("", 14, ui.dim, false);
    ui.put(page, runtime, 6);
    ui.put(page, reader, 16);
    ui.put(page, readingTime, 4);
    ui.put(page, network, 14);
    ui.put(page, connectionTime, 4);
    ui.put(page, endings, 16);
    ui.put(page, note, 14);
    panel = ui.protect(new AlertDialog.Builder(owner).setTitle("运行统计")
        .setView(scroll).setNeutralButton("开始统计", null)
        .setPositiveButton("完成", null).create());
    panel.setOnDismissListener(d -> { if (panel == d) close(); });
    panel.show();
    panel.getButton(AlertDialog.BUTTON_NEUTRAL).setOnClickListener(v -> {
      if (sync.trial().snapshot() == null && !sync.trial().failed()) sync.startTrial();
      else confirmClear();
    });
    render();
  }

  private void confirmWeek() {
    WeekRecorder week = sync.week();
    boolean clear = week.snapshot() != null || week.failed();
    var prompt = new AlertDialog.Builder(owner).setNegativeButton("取消", null);
    if (clear) {
      prompt.setTitle("清空手机诊断？")
          .setMessage("立即停止并清空手机的 7 天诊断。已发出的汇总仍保留在电脑。如需重新开始，请先清空两端，再分别开启。同步和本机累计统计不受影响。")
          .setPositiveButton("清空诊断", (d, which) -> week.clear());
    } else {
      prompt.setTitle("开启 7 天诊断？")
          .setMessage("按天统计运行时长、断线与恢复、入库和剪贴板更新次数。仅向也已开启诊断的配对电脑发送汇总。\n\n不记录内容、应用名或单次复制时间。7 天后停止计数，此后 48 小时内仍可补发汇总。可随时停止，两端分别清空。")
          .setPositiveButton("开启诊断", (d, which) -> sync.startWeek());
    }
    confirmation = ui.protect(prompt.create());
    confirmation.show();
    if (clear) confirmation.getButton(AlertDialog.BUTTON_POSITIVE).setTextColor(ui.warn);
  }

  private void renderWeek() {
    WeekRecorder week = sync.week();
    int[] values = week.snapshot();
    boolean clear = values != null || week.failed();
    weekAction.setEnabled(!week.clearing());
    weekAction.setText(clear ? "停止并清空诊断" : "开始 7 天诊断");
    weekAction.setTextColor(clear ? ui.warn : ui.blue);
    weekTitle.setTextColor(week.failed() ? ui.warn : ui.blue);
    if (week.clearing()) {
      weekTitle.setText("7 天诊断 · 正在清空");
      weekInfo.setText("");
    } else if (week.failed()) {
      weekTitle.setText("7 天诊断 · 数据不可用");
      weekInfo.setText("诊断已暂停，请检查存储后清空。同步不受影响。");
    } else if (values == null) {
      weekTitle.setText("7 天诊断 · 未开启");
      weekInfo.setText("两端开启后，在配对电脑查看每日同步汇总。不记录剪贴板内容。");
    } else {
      boolean complete = values[1] >= WeekStats.WINDOW / WeekStats.MINUTE;
      weekTitle.setText(complete ? "7 天诊断 · 已结束" : "7 天诊断 · 记录中");
      long written = WeekStats.total(values, WeekStats.Counter.WRITTEN)
          + WeekStats.total(values, WeekStats.Counter.UNLOCK_WRITTEN);
      weekInfo.setText(owner.getString(R.string.week_summary, Ui.localTime(values[0] * 60000L),
          WeekStats.total(values, WeekStats.Counter.CAPTURED),
          WeekStats.total(values, WeekStats.Counter.RECEIVED), written));
    }
  }

  private void confirmClear() {
    confirmation = ui.protect(new AlertDialog.Builder(owner).setTitle("停止并清空统计？")
        .setMessage("删除手机上的累计次数和耗时。同步、配对和历史记录不受影响。")
        .setNegativeButton("取消", null)
        .setPositiveButton("清空统计", (d, which) -> sync.trial().clear()).create());
    confirmation.show();
    confirmation.getButton(AlertDialog.BUTTON_POSITIVE).setTextColor(ui.warn);
  }

  void render() {
    if (panel == null) return;
    renderWeek();
    TrialRecorder trial = sync.trial();
    TrialStats.Snapshot s = trial.snapshot();
    Button action = panel.getButton(AlertDialog.BUTTON_NEUTRAL);
    boolean clear = s != null || trial.failed();
    action.setText(clear ? "停止并清空" : "开始统计");
    action.setTextColor(clear ? ui.warn : ui.blue);
    action.setEnabled(!trial.clearing());
    for (var view : new TextView[]{reader, network, endings})
      view.setVisibility(s == null ? View.GONE : View.VISIBLE);
    readingTime.setVisibility(s == null || s.reader().drops() == 0 ? View.GONE : View.VISIBLE);
    connectionTime.setVisibility(s == null || s.network().drops() == 0 ? View.GONE : View.VISIBLE);
    runtime.setTextColor(trial.failed() ? ui.warn : ui.blue);
    if (trial.clearing()) {
      runtime.setText("正在清空统计");
      note.setText("");
    } else if (s == null) {
      runtime.setText(trial.failed() ? "无法读取或清空统计" : "未开启");
      note.setText(trial.failed() ? "请检查手机存储后再次清空。同步不受影响。"
          : "点「开始统计」仅在手机累计中断次数和恢复耗时，手动停止前持续统计。独立于 7 天诊断，不向电脑发送。");
    } else {
      runtime.setText(owner.getString(s.active() ? R.string.trial_running : R.string.trial_paused,
          duration(s.runtimeMs())));
      reader.setText(owner.getString(R.string.trial_reader, s.reader().drops(), s.reader().recoveries()));
      readingTime.setText(timing(s.reader()));
      network.setText(owner.getString(R.string.trial_network, s.network().drops(), s.network().recoveries()));
      connectionTime.setText(timing(s.network()));
      endings.setText(owner.getString(R.string.trial_endings, s.timeouts(), s.interrupted()));
      String info = "恢复耗时包括锁屏等待。手动继续不计自动恢复。统计无法判断漏收条数。";
      if (s.interrupted() > 0) info = "异常结束可能少计运行时间。\n" + info;
      note.setText(trial.failed() ? "统计保存失败，重启后数据可能不完整。同步不受影响。" : info);
    }
  }

  static String timing(TrialStats.Counts counts) {
    if (counts.recoveries() == 0) return "暂无自动恢复耗时";
    return "平均 " + duration(counts.totalMs() / counts.recoveries())
        + " · 最长 " + duration(counts.longestMs());
  }

  static String duration(long ms) {
    long seconds = ms / 1000;
    if (seconds >= 3600) return seconds / 3600 + " 小时 " + seconds / 60 % 60 + " 分";
    if (seconds >= 60) return seconds / 60 + " 分 " + seconds % 60 + " 秒";
    if (ms > 0 && ms < 100) return "不足 0.1 秒";
    return seconds + (ms % 1000 < 100 ? "" : "." + ms % 1000 / 100) + " 秒";
  }

  void close() {
    if (confirmation != null) confirmation.dismiss();
    if (panel != null) panel.dismiss();
    confirmation = panel = null;
  }
}
