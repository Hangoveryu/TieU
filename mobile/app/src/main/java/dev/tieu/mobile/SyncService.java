package dev.tieu.mobile;

import android.app.Notification;
import android.app.NotificationChannel;
import android.app.NotificationManager;
import android.app.PendingIntent;
import android.app.Service;
import android.content.BroadcastReceiver;
import android.content.Context;
import android.content.Intent;
import android.content.IntentFilter;
import android.os.Build;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import rikka.shizuku.Shizuku;

/** User-started session. Stops on explicit pause, platform timeout or process death. */
public final class SyncService extends Service {
  static final String SESSION = "session";
  private static final String STOP = "dev.tieu.mobile.PAUSE";
  private static final String CHANNEL = "text-sync";
  private long session;
  private Sync sync;
  private final Handler main = new Handler(Looper.getMainLooper());
  private final Runnable refresh = this::update;
  private final Runnable changed = this::queueUpdate;
  private static final int[] UNLOCK_DELAYS = {80, 120, 180, 420, 2500};
  private boolean waking;
  private final Runnable refreshAfterWake = () -> {
    waking = false;
    update();
  };
  private int nextCheck;
  private final Runnable unlock = () -> checkUnlock(false);
  private final Shizuku.OnBinderReceivedListener manager = () -> sync.managerReturned();
  private boolean observing;
  private String shown;
  private final BroadcastReceiver screen = new BroadcastReceiver() {
    @Override public void onReceive(Context context, Intent intent) {
      main.removeCallbacks(unlock);
      main.removeCallbacks(refresh);
      if (Intent.ACTION_SCREEN_OFF.equals(intent.getAction())) {
        main.removeCallbacks(refreshAfterWake);
        waking = false;
        sync.screenOff();
        update();
      } else {
        // Updating the notification makes synchronous system calls. Let the
        // first incoming batch reach the reader before doing that UI work.
        if (!waking) {
          waking = true;
          main.postDelayed(refreshAfterWake, 900);
        }
        nextCheck = 0;
        checkUnlock(Intent.ACTION_SCREEN_ON.equals(intent.getAction()));
      }
    }
  };

  private void checkUnlock(boolean screenOn) {
    // Some locks release Keyguard slightly after USER_PRESENT.
    if (screenOn) sync.screenOn();
    if (!sync.unlocked() && nextCheck < UNLOCK_DELAYS.length && sync.state().automatic)
      main.postDelayed(unlock, UNLOCK_DELAYS[nextCheck++]);
    update();
  }

  @Override public void onCreate() {
    super.onCreate();
    sync = Sync.get(this);
    getSystemService(NotificationManager.class).createNotificationChannel(
        new NotificationChannel(CHANNEL, "局域网同步", NotificationManager.IMPORTANCE_LOW));
    IntentFilter filter = new IntentFilter(Intent.ACTION_USER_PRESENT);
    filter.addAction(Intent.ACTION_SCREEN_ON);
    filter.addAction(Intent.ACTION_SCREEN_OFF);
    if (Build.VERSION.SDK_INT >= 33) registerReceiver(screen, filter, RECEIVER_NOT_EXPORTED);
    else registerReceiver(screen, filter);
    Shizuku.addBinderReceivedListener(manager);
  }

  private String summary(Sync.State s) {
    if (!s.paired) return s.message;
    String link = s.connected ? "已连接电脑" : "等待电脑连接";
    String mode = !s.automatic ? "手动发送" : !Clips.interactive(this) ? "解锁后检查读取"
        : s.reader == ReaderRecovery.Phase.OFF ? "正在准备读取" : s.reader.label;
    return link + " · " + mode;
  }

  private void queueUpdate() {
    // A receipt and a transfer status often arrive in the same turn.
    if (observing && !waking && !main.hasCallbacks(refresh)) main.postDelayed(refresh, 100);
  }

  private void update() {
    if (!observing || waking) return;
    Sync.State state = sync.state();
    if (!state.running) return;
    String next = summary(state);
    if (next.equals(shown)) return;
    try {
      NotificationManager notifications = getSystemService(NotificationManager.class);
      if (notifications.areNotificationsEnabled()) notifications.notify(601, notification(next));
      shown = next;
    } catch (RuntimeException ignored) { /* Notifications may be disabled during a session. */ }
  }

  @Override public int onStartCommand(Intent intent, int flags, int id) {
    if (intent == null || STOP.equals(intent.getAction())) {
      sync.stop();
      stopSelf();
      return START_NOT_STICKY;
    }
    session = intent.getLongExtra(SESSION, 0);
    try {
      shown = summary(sync.state());
      startForeground(601, notification(shown));
    } catch (RuntimeException unavailable) {
      sync.ended(session, "系统未允许前台服务，已暂停");
      stopSelfResult(id);
      return START_NOT_STICKY;
    }
    observing = true;
    sync.observe(changed);
    if (!sync.begin(session)) stopSelfResult(id);
    return START_NOT_STICKY;
  }

  private Notification notification(String text) {
    PendingIntent open = PendingIntent.getActivity(this, 0, new Intent(this, MainActivity.class),
        PendingIntent.FLAG_IMMUTABLE);
    PendingIntent pause = PendingIntent.getService(this, 0,
        new Intent(this, SyncService.class).setAction(STOP), PendingIntent.FLAG_IMMUTABLE);
    return new Notification.Builder(this, CHANNEL).setSmallIcon(R.drawable.ic_status)
        .setContentTitle("贴友 · 局域网同步").setContentText(text)
        .setVisibility(Notification.VISIBILITY_PRIVATE)
        .setOnlyAlertOnce(true).setShowWhen(false).setOngoing(true).setContentIntent(open)
        .addAction(new Notification.Action.Builder(null, "暂停同步", pause).build()).build();
  }

  @Override public void onTimeout(int id, int type) {
    sync.timedOut(session);
    stopSelf();
  }

  @Override public void onDestroy() {
    observing = false;
    main.removeCallbacksAndMessages(null);
    sync.unobserve(changed);
    unregisterReceiver(screen);
    Shizuku.removeBinderReceivedListener(manager);
    sync.ended(session, "后台服务已停止");
    stopForeground(STOP_FOREGROUND_REMOVE);
    super.onDestroy();
  }

  @Override public IBinder onBind(Intent intent) { return null; }
}
