package dev.tieu.mobile;

import android.annotation.SuppressLint;
import android.app.Activity;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.Intent;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import java.io.IOException;
import java.util.ArrayList;
import java.util.List;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.function.Consumer;

/** Main-thread model. Database and Android Keystore operations use the same serial worker. */
final class Sync implements SyncLink.Listener, ClipboardAccess.Listener {
  static final class Row {
    final long id, createdAt;
    final boolean remote;
    final String text;
    Row(long id, long createdAt, boolean remote, String text) {
      this.id = id;
      this.createdAt = createdAt;
      this.remote = remote;
      this.text = text;
    }

    @Override public int hashCode() { return Long.hashCode(id); }

    @Override public boolean equals(Object other) {
      return other instanceof Row row && row.id == id && row.createdAt == createdAt
          && row.remote == remote && row.text.equals(text);
    }
  }

  static final class State {
    final boolean paired, running, connected, automatic, receiving, watching, busy;
    final boolean codes, changingCodes, revokeFailed, legacyDesktop;
    final String message;
    final int pending;
    final long lastSync, historyRevision;
    final ReaderRecovery.Phase reader;
    final Receipt receipt;

    private State(Sync model) {
      paired = model.paired;
      running = model.running;
      connected = model.connected;
      automatic = model.savedOptions.automatic();
      receiving = model.savedOptions.receiving();
      codes = model.codes;
      changingCodes = model.changingCodes;
      revokeFailed = model.revokeFailed;
      legacyDesktop = connected && model.link != null && !model.link.supportsCodes();
      reader = model.recovery.phase();
      watching = reader == ReaderRecovery.Phase.ACTIVE;
      historyRevision = model.historyRevision;
      busy = model.busy;
      pending = model.pending;
      lastSync = model.lastSync;
      message = model.message;
      receipt = model.latestReceipt();
    }
  }

  // Constructed only with the process application context. Activity listeners unregister in onStop.
  @SuppressLint("StaticFieldLeak") private static Sync instance;
  static synchronized Sync get(Context context) {
    if (instance == null) instance = new Sync(context.getApplicationContext());
    return instance;
  }

  private final Context context;
  private final SyncStore store;
  private final TrialRecorder trial;
  private final WeekRecorder week;
  private final Handler main = new Handler(Looper.getMainLooper());
  private final ExecutorService db = Executors.newSingleThreadExecutor();
  private final ArrayList<Runnable> listeners = new ArrayList<>();
  private boolean ready, paired, running, connected, automatic, receiving, busy;
  private ClipboardConsent.Options savedOptions = new ClipboardConsent.Options(false, false);
  private boolean changingOptions, optionsFailed;
  private boolean pairing, removalFailed;
  private boolean suspended;
  private long unlockedAt = -1;
  private UnlockCopy onUnlock;
  private Receipt receipt = Receipt.NONE;
  private boolean codes, changingCodes, revokeFailed;
  private long codesAfter;
  private long account, session, lastSync, receiveAfter, historyRevision;
  private final ReaderRecovery recovery = new ReaderRecovery();
  private final Runnable retryReader = this::startReader;
  private int pending;
  private String message = "正在读取本机记录";
  private SyncLink link;
  private ClipboardAccess access;

  private Sync(Context app) {
    context = app;
    week = new WeekRecorder(context, db, main, this::notifyUi);
    store = new SyncStore(context, week);
    trial = new TrialRecorder(context, db, main, this::notifyUi);
    db.execute(() -> {
      try {
        SyncStore.Info info = store.info();
        ClipboardConsent.Options options = store.restoreOptions();
        trial.restore(info.paired());
        week.restore(info.paired());
        main.post(() -> {
          ready = true;
          update(info);
          savedOptions = options;
          automatic = options.automatic();
          receiving = options.receiving();
          codes = info.codes();
          message = paired ? "同步已暂停" : busy ? "配对未完成，可继续连接或取消" : "尚未配对";
          notifyUi();
        });
      } catch (RuntimeException error) {
        main.post(() -> {
          message = "无法打开本机历史，请检查可用空间";
          notifyUi();
        });
      }
    });
  }

  void observe(Runnable listener) {
    if (!listeners.contains(listener)) listeners.add(listener);
  }

  void unobserve(Runnable listener) { listeners.remove(listener); }

  State state() { return new State(this); }

  long sessionId() { return session; }

  TrialRecorder trial() { return trial; }

  WeekRecorder week() { return week; }

  void startWeek() {
    if (ready && paired) week.enable(link != null, connected,
        recovery.phase() == ReaderRecovery.Phase.ACTIVE);
  }

  void startTrial() {
    if (ready && paired) trial.enable(link != null, connected,
        recovery.phase() == ReaderRecovery.Phase.ACTIVE);
  }

  private void notifyUi() {
    trial.update(paired && link != null, connected, recovery.phase() == ReaderRecovery.Phase.ACTIVE);
    week.update(paired && link != null, connected, recovery.phase() == ReaderRecovery.Phase.ACTIVE);
    for (Runnable listener : new ArrayList<>(listeners)) listener.run();
  }

  private void update(SyncStore.Info info) {
    if (info == null) return;
    paired = info.paired();
    busy = info.configured() && !paired;
    pending = info.pending();
  }

  void pair(String code, boolean includeHistory) {
    if (!ready || paired || busy || running) return;
    Peer peer;
    try {
      peer = Peer.parse(code);
    } catch (IOException | RuntimeException invalid) {
      message = "配对码无效，请扫描贴友电脑端的二维码";
      notifyUi();
      return;
    }
    long identity = ++account;
    long desired = ++session;
    busy = pairing = true;
    message = "正在安全保存配对信息";
    notifyUi();
    db.execute(() -> {
      try {
        // Never allow a later restart with a new peer to reuse older consent.
        if (!week.resetForPairing()) throw new IOException();
        store.begin(peer, includeHistory);
        SyncStore.Info info = store.info();
        main.post(() -> {
          if (account != identity) return;
          pairing = false;
          update(info);
          if (desired == session) start();
          else notifyUi();
        });
      } catch (Exception unavailable) {
        main.post(() -> {
          if (account != identity) return;
          pairing = busy = false;
          message = "未能安全保存配对信息，请重试";
          notifyUi();
        });
      }
    });
  }

  void start() {
    if (!ready || running || pairing || removalFailed || revokeFailed || changingCodes || !(busy || paired)) return;
    if (changingOptions || optionsFailed) {
      message = optionsFailed ? "设置未保存，请在同步设置中重试" : "正在保存设置，请稍后继续同步";
      notifyUi();
      return;
    }
    running = true;
    message = busy ? "正在配对" : "正在连接电脑";
    long requested = ++session;
    try {
      context.startForegroundService(new Intent(context, SyncService.class)
          .putExtra(SyncService.SESSION, requested));
    } catch (RuntimeException unavailable) {
      running = false;
      message = "无法启动同步，请在前台重试";
    }
    notifyUi();
  }

  boolean begin(long requested) {
    if (!running || session != requested || link != null) return false;
    link = new SyncLink(store, db, this, week);
    new Thread(link, "TieU-LAN").start();
    trial.update(paired, false, false);
    week.update(paired, false, false);
    startReader();
    return true;
  }

  private void startReader() {
    if (!running || link == null || !paired || !automatic || access != null) return;
    main.removeCallbacks(retryReader);
    boolean unlocked = Clips.interactive(context);
    long now = SystemClock.elapsedRealtime();
    ReaderRecovery.Phase previous = recovery.phase();
    if (recovery.begin(now, unlocked)) {
      access = new ClipboardAccess(context, this);
      access.allowCodes(canShareCodes());
      access.start();
    } else if (unlocked && recovery.delay(now) > 0) {
      main.postDelayed(retryReader, recovery.delay(now));
    }
    if (previous != recovery.phase()) notifyUi();
  }

  void checkReader() {
    if (!running || link == null || !paired || !automatic || !Clips.interactive(context)) return;
    if (access != null) access.checkHealth();
    else startReader();
  }

  void screenOff() {
    if (!suspended) {
      onUnlock = null;
      if (receipt == Receipt.HELD) receipt = Receipt.LOCKED;
    }
    unlockedAt = -1;
    suspended = true;
    if (access != null) access.cancelPendingWrite();
  }

  void screenOn() {
    // A network prompt never authorizes locked clipboard access.
    if (running && paired && automatic && receiving && link != null && !recovery.phase().blocked())
      link.screenOn();
  }

  boolean unlocked() {
    if (!Clips.interactive(context)) return false;
    if (suspended) {
      suspended = false;
      unlockedAt = SystemClock.elapsedRealtime();
      if (onUnlock != null) onUnlock.open(unlockedAt);
    }
    if (link != null) link.unlocked();
    applyOnUnlock();
    // The check above already verified interactivity. A write still checks
    // again in the reader itself, including after crossing both binders.
    if (access != null) access.checkHealth();
    else startReader();
    return true;
  }

  // Only a live, accepted network item can enter here. Keep the latest
  // reference for this running session, never replay the history on wake.
  private void holdForUnlock(String text, long copied, long wall, long elapsed, boolean interactive) {
    week.count(WeekStats.Counter.HELD, 1);
    UnlockCopy copy = new UnlockCopy(copied, wall, elapsed);
    if (!suspended) copy.open(unlockedAt);
    boolean awake = interactive && recovery.phase() == ReaderRecovery.Phase.ACTIVE;
    onUnlock = copy;
    db.execute(() -> {
      long id;
      try { id = store.remoteId(text, copied); }
      catch (RuntimeException unavailable) { id = 0; }
      long row = id;
      // remoteId has already verified this exact text, timestamp and origin.
      // Never keep a second body with the reference during sleep.
      String verified = awake && row > 0 ? text : null;
      main.post(() -> {
        if (onUnlock != copy) return;
        if (row == 0) {
          onUnlock = null;
          if (receipt == Receipt.HELD) showReceipt(Receipt.HISTORY);
          return;
        }
        copy.row = row;
        if (verified != null && eligible(copy) && copy.beginRead()) {
          release(copy, verified, SystemClock.elapsedRealtime() + 1500);
        } else applyOnUnlock();
      });
    });
    // A receipt can precede the system broadcast. Replace the older candidate
    // before attempting to open the session, then notify the UI last.
    if (interactive && suspended) unlocked();
    showReceipt(Receipt.HELD);
  }

  private boolean eligible(UnlockCopy copy) {
    return running && paired && automatic && receiving && link != null && link.running()
        && !suspended && access != null && recovery.phase() == ReaderRecovery.Phase.ACTIVE
        && copy.valid(System.currentTimeMillis(), SystemClock.elapsedRealtime());
  }

  private boolean readyForUnlock(UnlockCopy copy) {
    return eligible(copy) && Clips.interactive(context);
  }

  private void applyOnUnlock() {
    UnlockCopy copy = onUnlock;
    if (copy == null || !readyForUnlock(copy) || !copy.beginRead()) return;
    long expires = SystemClock.elapsedRealtime() + 1500;
    db.execute(() -> {
      String stored;
      try { stored = store.remoteText(copy.row, copy.copied); }
      catch (RuntimeException unavailable) { stored = null; }
      String text = stored;
      main.post(() -> release(copy, text, expires));
    });
  }

  private void release(UnlockCopy copy, String text, long expires) {
    if (onUnlock != copy) return;
    onUnlock = null;
    if (text != null && TextPolicy.allow(text) && readyForUnlock(copy)
        && SystemClock.elapsedRealtime() < expires) {
      if (receipt == Receipt.HELD) receipt = Receipt.UNCONFIRMED;
      access.apply(link, null, text, copy.copied, expires, copy.heldSince);
    } else if (receipt == Receipt.HELD) showReceipt(text == null ? Receipt.HISTORY : Receipt.EXPIRED);
  }

  void managerReturned() {
    if (recovery.phase() != ReaderRecovery.Phase.MANAGER) return;
    recovery.managerReturned(SystemClock.elapsedRealtime());
    startReader();
    notifyUi();
  }

  private void stopReader() {
    onUnlock = null;
    receipt = Receipt.NONE;
    unlockedAt = -1;
    suspended = false;
    main.removeCallbacks(retryReader);
    recovery.reset();
    ClipboardAccess prior = access;
    access = null;
    if (prior != null) prior.close();
  }

  void stop() {
    halt(busy ? "配对已暂停" : "同步已暂停", TrialStats.End.USER);
    context.stopService(new Intent(context, SyncService.class));
  }

  void ended(long requested, String reason) {
    if (running && requested == session) halt(reason);
  }

  void timedOut(long requested) {
    if (!running || requested != session) return;
    halt("已达系统后台时限，请回到贴友重新开启", TrialStats.End.TIMEOUT);
  }

  private void halt(String reason) {
    halt(reason, TrialStats.End.INTERRUPTED);
  }

  private void halt(String reason, TrialStats.End cause) {
    trial.stop(cause);
    week.stop(cause == TrialStats.End.USER);
    session++;
    running = connected = false;
    SyncLink prior = link;
    link = null;
    if (prior != null) prior.stop();
    stopReader();
    message = reason;
    notifyUi();
  }

  void forget() {
    if (!ready) return;
    account++;
    ready = false;
    stop();
    trial.clear();
    week.clear();
    paired = busy = pairing = automatic = receiving = codes = false;
    savedOptions = new ClipboardConsent.Options(false, false);
    changingOptions = optionsFailed = false;
    changingCodes = revokeFailed = false;
    pending = 0;
    lastSync = 0;
    message = "正在解除配对";
    notifyUi();
    db.execute(() -> {
      try {
        store.forget();
        main.post(() -> {
          ready = true;
          removalFailed = false;
          message = "已解除配对，保留本机历史";
          notifyUi();
        });
      } catch (Exception error) {
        main.post(() -> {
          // Do not accept another scanner input until durable removal succeeds.
          ready = busy = true;
          removalFailed = true;
          message = "解除配对未完成，请重试";
          notifyUi();
        });
      }
    });
  }

  void setAutomatic(boolean enabled) {
    if (!ready || !paired || changingOptions) return;
    if (!enabled || access == null) {
      trial.manualReaderChange();
      week.manualReaderChange();
    }
    if (enabled && access == null) {
      onUnlock = null;
      receipt = Receipt.NONE;
      unlockedAt = -1;
    }
    if (!enabled) {
      automatic = false;
      receiving = false;
      stopReader();
    }
    saveOptions(enabled, receiving, enabled);
  }

  void setReceiving(boolean enabled) {
    if (!ready || !paired || changingOptions || (enabled && !automatic)) return;
    if (enabled != receiving) receipt = Receipt.NONE;
    if (!enabled) receiving = false;
    saveOptions(automatic, enabled, false);
  }

  private boolean canShareCodes() { return codes && !changingCodes && !revokeFailed; }

  boolean setCodes(boolean enabled) {
    if (!ready || !paired || changingCodes || enabled == codes) return false;
    if (enabled && (link == null || !link.supportsCodes())) return false;
    long identity = account;
    changingCodes = true;
    if (access != null) access.allowCodes(false);
    // Publish a changed switch only after SQLite commits both consent and queue.
    db.execute(() -> {
      try {
        SyncStore.Info info = store.shareCodes(enabled);
        main.post(() -> {
          if (account != identity) return;
          update(info);
          codes = info.codes();
          codesAfter = System.currentTimeMillis();
          changingCodes = revokeFailed = false;
          if (access != null) access.allowCodes(codes);
          if (!running) message = "同步已暂停";
          if (link != null) link.prompt();
          notifyUi();
        });
      } catch (RuntimeException failed) {
        main.post(() -> {
          if (identity != account) return;
          changingCodes = false;
          revokeFailed = !enabled;
          halt(enabled ? "未能开启验证码同步，请检查存储空间" : "未能关闭，请在同步设置中重试");
          context.stopService(new Intent(context, SyncService.class));
        });
      }
    });
    // Enqueue the revocation first. A new revision can only prepare behind
    // that transaction. A failed transaction also blocks the database sender.
    if (!enabled && link != null) link.revokeCodes();
    notifyUi();
    return true;
  }

  private void saveOptions(boolean capture, boolean write, boolean startReading) {
    long identity = account;
    changingOptions = true;
    ClipboardConsent.Options options = new ClipboardConsent.Options(capture, write);
    if (!write) {
      onUnlock = null;
      if (access != null) access.cancelPendingWrite();
    }
    // Revocation takes effect immediately. Grants and the visible switches
    // follow the durable decision, never an optimistic in-memory setting.
    db.execute(() -> {
      try {
        store.options(options);
        main.post(() -> {
          if (identity != account) return;
          changingOptions = optionsFailed = false;
          savedOptions = options;
          automatic = capture;
          if (write && !receiving) receiveAfter = System.currentTimeMillis();
          receiving = write;
          if (!running) message = "同步已暂停";
          if (startReading && access == null) {
            recovery.reset();
            startReader();
          }
          notifyUi();
        });
      } catch (RuntimeException failed) {
        main.post(() -> {
          if (identity != account) return;
          changingOptions = false;
          optionsFailed = (savedOptions.automatic() && !capture) || (savedOptions.receiving() && !write);
          halt("自动设置未保存，已暂停同步，请检查存储空间后重试");
          context.stopService(new Intent(context, SyncService.class));
        });
      }
    });
    notifyUi();
  }

  void includeHistory() {
    if (!paired) return;
    if (access != null) access.cancelStartup();
    change(store::includeHistory, false);
  }

  void history(String query, Consumer<List<Row>> result) {
    db.execute(() -> {
      try {
        List<Row> rows = store.history(query);
        main.post(() -> result.accept(rows));
      } catch (RuntimeException unavailable) {
        main.post(() -> {
          message = "无法读取本机历史";
          result.accept(new ArrayList<>());
        });
      }
    });
  }

  void delete(long id) {
    if (onUnlock != null && (onUnlock.row == id || onUnlock.row == 0)) {
      onUnlock = null;
      if (receipt == Receipt.HELD) receipt = Receipt.NONE;
    }
    if (access != null) access.cancelPendingWrite();
    change(() -> store.delete(id));
  }

  void clear() {
    onUnlock = null;
    receipt = Receipt.NONE;
    if (access != null) {
      access.cancelStartup();
      access.cancelPendingWrite();
    }
    change(store::clear);
  }

  private void change(Runnable action) { change(action, true); }

  private void change(Runnable action, boolean historyChanged) {
    if (!ready) return;
    long identity = account;
    db.execute(() -> {
      try {
        action.run();
        SyncStore.Info info = store.info();
        main.post(() -> {
          if (account != identity) return;
          update(info);
          if (historyChanged) historyRevision++;
          if (link != null) link.prompt();
          notifyUi();
        });
      } catch (RuntimeException unavailable) {
        main.post(() -> {
          if (identity != account) return;
          halt("保存失败，已暂停同步，请检查本机存储");
          context.stopService(new Intent(context, SyncService.class));
        });
      }
    });
  }

  String sendClipboard(Activity activity) {
    if (!ready) return "本机历史暂不可用";
    try {
      if (!activity.hasWindowFocus() || !Clips.interactive(activity)) return "请先解锁并回到贴友";
      String text = Clips.read(activity.getSystemService(ClipboardManager.class), true, 0, true);
      if (text == null) return "仅支持 16 KiB 内未标记敏感的普通文字，密码和密钥除外";
      if (TextPolicy.classify(text) == TextPolicy.Kind.CODE && !canShareCodes())
        return paired ? "已过滤验证码，可在同步设置中开启「同步验证码」" : "已过滤验证码，配对后可在同步设置中开启";
      if (!activity.hasWindowFocus() || !Clips.interactive(activity)) return "请先解锁并回到贴友";
      long copied = System.currentTimeMillis();
      // This is the send time, not a verified time of clipboard creation.
      if (access != null) access.cancelStartup();
      change(() -> store.local(text, copied, null));
      return paired || busy ? "已加入待同步队列" : "已加入本机历史";
    } catch (RuntimeException unavailable) {
      return "暂时无法读取剪贴板";
    }
  }

  String copy(Activity activity, String text) {
    try {
      if (!activity.hasWindowFocus() || !Clips.interactive(activity)) return "请先解锁并回到贴友";
      // An explicit tap may reuse a saved code after sharing is turned off.
      if (!TextPolicy.allowLocal(text, true)) return "这条内容无法复制";
      if (access != null) access.cancelStartup();
      Clips.write(activity.getSystemService(ClipboardManager.class), text);
      return "已复制";
    } catch (RuntimeException unavailable) {
      return "无法写入剪贴板";
    }
  }

  @Override public void readerStatus(ClipboardAccess source, ClipboardAccess.Failure failure) {
    if (source != access || !running || !paired || !automatic) return;
    long now = SystemClock.elapsedRealtime();
    if (failure == null) {
      recovery.ready(now);
      // A transient reader restart on unlock must not move an existing
      // user's consent boundary past a just-arriving live copy.
      if (receiveAfter == 0 || !UnlockCopy.recovering(unlockedAt, now))
        receiveAfter = System.currentTimeMillis();
      applyOnUnlock();
    } else {
      access = null;
      recovery.fail(failure, now);
      if (recovery.phase().blocked()) {
        onUnlock = null;
        if (receipt == Receipt.HELD) receipt = Receipt.UNAVAILABLE;
        unlockedAt = -1;
        // A later user grant or manager restart cannot demonstrate self-recovery.
        trial.update(true, connected, false);
        trial.manualReaderChange();
        week.update(true, connected, false);
        week.manualReaderChange();
      }
      // A replacement binder may already have arrived before the old death callback.
      if (failure == ClipboardAccess.Failure.MANAGER && source.hasReplacement())
        recovery.managerReturned(now);
      startReader();
    }
    notifyUi();
  }

  @Override public void captured(String text, long at, StartupCopy startup) {
    if (onUnlock != null && at > onUnlock.copied) {
      onUnlock = null;
      if (receipt == Receipt.HELD) showReceipt(Receipt.NEWER);
    }
    if (!running || !automatic || recovery.phase() != ReaderRecovery.Phase.ACTIVE
        || !paired || !TextPolicy.allowLocal(text, canShareCodes() && at > codesAfter)) return;
    SyncLink session = link;
    change(() -> {
      long sequence = store.local(text, at, startup);
      if (session != null) session.copyQueued(sequence);
    });
  }

  private Receipt latestReceipt() {
    if (receipt != Receipt.HELD || suspended) return receipt;
    if (onUnlock == null || !onUnlock.valid(System.currentTimeMillis(), SystemClock.elapsedRealtime()))
      return Receipt.EXPIRED;
    return recovery.phase() == ReaderRecovery.Phase.ACTIVE ? Receipt.UNCONFIRMED : Receipt.RECOVERING;
  }

  private void showReceipt(Receipt result) {
    if (receipt == result) return;
    receipt = result;
    notifyUi();
  }

  @Override public void writeResult(Receipt result, boolean onUnlock) {
    week.count(result.counter(onUnlock), 1);
    // A later history-only batch can arrive before an earlier Binder receipt.
    // Its status wins, even though the older write is still counted.
    if (receipt == Receipt.UNCONFIRMED) showReceipt(result);
  }

  @Override public void historyOnly(SyncLink sender, Receipt reason) {
    main.post(() -> {
      if (sender == link && running) showReceipt(Receipt.history(automatic && receiving, reason));
    });
  }

  static boolean redundant(boolean connected, String previous, boolean online, String issue,
      boolean hasSnapshot) {
    return connected == online && !hasSnapshot && (online || previous.equals(issue));
  }

  @Override public void status(SyncLink sender, boolean online, String issue, SyncStore.Info info,
      SyncLink.Transfer transfer) {
    main.post(() -> {
      if (sender != link) return;
      if (redundant(connected, message, online, issue, info != null)) return;
      boolean newlyOnline = online && !connected;
      connected = online;
      update(info);
      if (transfer != SyncLink.Transfer.NONE) lastSync = System.currentTimeMillis();
      if (transfer == SyncLink.Transfer.RECEIVED) historyRevision++;
      message = online ? "已连接电脑" : issue;
      if (newlyOnline) checkReader();
      notifyUi();
    });
  }

  @Override public void received(SyncLink sender, Wire channel, String text, long copied, long expires) {
    main.post(() -> {
      long elapsed = SystemClock.elapsedRealtime();
      long wall = System.currentTimeMillis();
      if (sender != link || !running) return;
      if (!automatic || !receiving) { showReceipt(Receipt.DISABLED); return; }
      if (!sender.live(channel) || !connected) { showReceipt(Receipt.DISCONNECTED); return; }
      if (recovery.phase().blocked()) { showReceipt(Receipt.UNAVAILABLE); return; }
      if (copied <= receiveAfter) { showReceipt(Receipt.HISTORY); return; }
      if (elapsed >= expires || !Freshness.recent(copied, wall)) { showReceipt(Receipt.EXPIRED); return; }
      boolean interactive = Clips.interactive(context);
      if (!interactive && !suspended) screenOff();
      // A queued pre-unlock copy can arrive just after the reader has rebound.
      // Its registration time is not a new local copy. Use the same guarded
      // unlock path whether the reader became available before or after delivery.
      boolean recovering = UnlockCopy.recovering(unlockedAt, elapsed)
          && (recovery.phase() != ReaderRecovery.Phase.ACTIVE || copied <= wall - (elapsed - unlockedAt));
      if (onUnlock != null && onUnlock.copied > copied && onUnlock.valid(wall, elapsed)) {
        if (interactive && suspended) unlocked();
        return;
      }
      if (suspended || recovering) {
        holdForUnlock(text, copied, wall, elapsed, interactive);
      } else {
        onUnlock = null;
        if (access != null && recovery.phase() == ReaderRecovery.Phase.ACTIVE) {
          receipt = Receipt.UNCONFIRMED;
          access.apply(sender, channel, text, copied, expires, 0);
        } else showReceipt(Receipt.UNAVAILABLE);
      }
    });
  }

  @Override public void failed(SyncLink sender, String reason) {
    main.post(() -> {
      if (sender != link) return;
      halt(reason);
      context.stopService(new Intent(context, SyncService.class));
    });
  }
}
