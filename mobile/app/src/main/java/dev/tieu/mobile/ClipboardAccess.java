package dev.tieu.mobile;

import android.content.ComponentName;
import android.content.Context;
import android.content.ServiceConnection;
import android.os.Binder;
import android.os.Handler;
import android.os.IBinder;
import android.os.Looper;
import android.os.RemoteException;
import android.os.SystemClock;
import java.lang.ref.WeakReference;
import java.util.concurrent.LinkedBlockingQueue;
import java.util.concurrent.ThreadPoolExecutor;
import java.util.concurrent.TimeUnit;
import java.util.function.Consumer;
import moe.shizuku.server.IShizukuService;
import rikka.shizuku.Shizuku;

/** One binding attempt. Only main can start, check or close it. */
final class ClipboardAccess {
  enum Failure { TRANSIENT, MANAGER, DENIED, UNSUPPORTED }

  interface Listener {
    void readerStatus(ClipboardAccess source, Failure failure);
    void captured(String text, long at, StartupCopy startup);
    void writeResult(Receipt result, boolean onUnlock);
  }

  // Manager bind/unbind calls are synchronous. Keep them ordered off main and
  // retire the thread when idle. A rapid restart gets its own connection tag.
  private static final ThreadPoolExecutor BINDINGS = new ThreadPoolExecutor(
      0, 1, 15, TimeUnit.SECONDS, new LinkedBlockingQueue<>(), r -> new Thread(r, "TieU-Bind"));
  private final Handler main = new Handler(Looper.getMainLooper());
  private final Shizuku.UserServiceArgs args;
  private final Listener listener;
  private volatile IBinder manager;
  private volatile IClipAccess remote;
  private volatile boolean closed;
  private volatile boolean codes;
  private volatile StartupCopy startup;
  void cancelStartup() {
    StartupCopy copy = startup;
    if (copy != null) copy.cancel();
  }
  void allowCodes(boolean enabled) {
    if (!enabled) cancelPendingWrite();
    codes = enabled;
  }
  // One short-lived permit per write. A later request can have the same
  // millisecond deadline, so the deadline alone cannot identify a request.
  private record Permit(long token, long expires, SyncLink sender, Wire channel, boolean onUnlock) {}
  private volatile Permit permit;
  private long nextToken;
  private boolean ready;
  private boolean checking;
  private boolean bindingRequested; // Only accessed on BINDINGS.

  ClipboardAccess(Context context, Listener listener) {
    this.listener = listener;
    args = new Shizuku.UserServiceArgs(new ComponentName(context, AuthorizedReader.class))
        .tag("dev.tieu.mobile.reader." + SystemClock.elapsedRealtimeNanos())
        .daemon(false).processNameSuffix("reader").version(BuildConfig.VERSION_CODE).debuggable(false);
  }

  private final IBinder.DeathRecipient death = () -> failLater(Failure.TRANSIENT);
  private final Shizuku.OnBinderDeadListener gone = () -> main.post(() -> {
    if (!active()) failed(Failure.MANAGER);
  });

  private static boolean current(IBinder binder) {
    return binder != null && binder == Shizuku.getBinder() && binder.isBinderAlive();
  }

  // The SDK caches positive permission results. Always ask this exact server,
  // including after a revocation or restart. Never prompt from a background task.
  private static Failure grant(IBinder binder, boolean checkIdentity) {
    if (!current(binder)) return Failure.MANAGER;
    Failure result;
    try {
      IShizukuService service = IShizukuService.Stub.asInterface(binder);
      if (checkIdentity && (service.getVersion() < 13 || service.getUid() != 2000)) {
        result = Failure.UNSUPPORTED;
      } else {
        result = service.checkSelfPermission() ? null : Failure.DENIED;
      }
    } catch (SecurityException denied) {
      result = Failure.DENIED;
    } catch (RemoteException | RuntimeException unavailable) {
      result = Failure.TRANSIENT;
    }
    return current(binder) ? result : Failure.MANAGER;
  }

  static void checkGrant(Consumer<Failure> callback) {
    Handler ui = new Handler(Looper.getMainLooper());
    BINDINGS.execute(() -> {
      IBinder binder = Shizuku.getBinder();
      Failure result = grant(binder, true);
      ui.post(() -> callback.accept(current(binder) ? result : Failure.MANAGER));
    });
  }

  // A replacement manager must not inherit this session. isBinderAlive() is a
  // local check. A ping for every clipboard event would add another round trip.
  private boolean active() {
    return !closed && current(manager);
  }

  boolean hasReplacement() {
    IBinder binder = Shizuku.getBinder();
    return binder != manager && current(binder);
  }

  // Worker threads only. A successful bind has already checked the server's UID
  // and version. That identity cannot change without changing the binder.
  private boolean authorized() {
    if (closed) return false;
    Failure result = grant(manager, false);
    if (result == null && active()) return true;
    failLater(result == null ? Failure.MANAGER : result);
    return false;
  }

  // Only on explicit foreground/unlock events. Binding has its own timeout.
  void checkHealth() {
    IClipAccess reader = remote;
    if (closed || checking || !ready || reader == null) return;
    checking = true;
    BINDINGS.execute(() -> {
      if (closed) return;
      Failure result = grant(manager, true);
      if (result == null) {
        try {
          if (!reader.asBinder().pingBinder()) result = Failure.TRANSIENT;
        } catch (RuntimeException unavailable) {
          result = Failure.TRANSIENT;
        }
      }
      Failure issue = result;
      main.post(() -> {
        checking = false;
        if (closed || reader != remote) return;
        if (issue != null) failed(issue);
        else if (!active()) failed(Failure.MANAGER);
      });
    });
  }

  private final IClipEvents.Stub events = new IClipEvents.Stub() {
    @Override public void requestRead(long ticket) {
      if (Binder.getCallingUid() != 2000) return;
      StartupCopy prior = startup;
      if (prior != null) prior.beginRead();
      IClipAccess reader = remote;
      if (reader == null || !authorized()) return;
      try {
        reader.allowRead(ticket, codes);
      } catch (RuntimeException | RemoteException unavailable) {
        failLater(Failure.TRANSIENT);
      }
    }

    @Override public void readSkipped(boolean duplicate) {
      if (Binder.getCallingUid() != 2000) return;
      StartupCopy prior = startup;
      if (prior != null) prior.ignored(duplicate);
    }

    @Override public boolean mayWrite(long token) {
      Permit current = permit;
      return Binder.getCallingUid() == 2000 && current != null && token == current.token()
          && authorized() && permit == current && SystemClock.elapsedRealtime() < current.expires()
          && (current.onUnlock() ? current.sender().running() : current.sender().live(current.channel()));
    }

    @Override public void ready(boolean success) {
      if (Binder.getCallingUid() != 2000) return;
      if (success && !authorized()) return;
      main.post(() -> {
        if (closed || ready) return;
        if (!success || !active()) {
          failed(Failure.TRANSIENT);
          return;
        }
        ready = true;
        listener.readerStatus(ClipboardAccess.this, null);
      });
    }
    @Override public void captured(String text, long at) {
      if (Binder.getCallingUid() != 2000) return;
      cancelStartup();
      if (text == null || text.length() > 16384 || !authorized()) return;
      StartupCopy copy = new StartupCopy(() -> {
        IClipAccess reader = remote;
        return reader != null && reader.asBinder().isBinderAlive() && authorized();
      });
      startup = copy;
      main.post(() -> {
        if (closed || !ready) { copy.cancel(); return; }
        if (!active()) failed(Failure.MANAGER);
        else listener.captured(text, at, copy);
      });
    }

    @Override public void writeResult(long token, boolean attempted, boolean confirmed) {
      complete(token, !attempted ? Receipt.UNAVAILABLE : confirmed ? Receipt.WRITTEN : Receipt.UNCONFIRMED);
    }

    @Override public void writeSkipped(long token, int reason) {
      complete(token, Receipt.skipped(reason));
    }
  };

  private void complete(long token, Receipt result) {
    if (Binder.getCallingUid() != 2000) return;
    main.post(() -> {
      Permit current = permit;
      if (closed || current == null || current.token() != token) return;
      permit = null;
      Receipt outcome = result;
      if (result == Receipt.UNAVAILABLE) {
        if (!current.onUnlock() && !current.sender().live(current.channel())) outcome = Receipt.DISCONNECTED;
        else if (SystemClock.elapsedRealtime() >= current.expires()) outcome = Receipt.EXPIRED;
      }
      listener.writeResult(outcome, current.onUnlock());
    });
  }

  // Shizuku may retain the connection if the manager dies mid-bind. It must
  // not retain this session or deliver callbacks to a newer instance.
  private static final class Connection extends WeakReference<ClipboardAccess> implements ServiceConnection {
    Connection(ClipboardAccess owner) { super(owner); }
    @Override public void onServiceConnected(ComponentName name, IBinder binder) {
      ClipboardAccess owner = get();
      if (owner != null) owner.connected(binder);
    }
    @Override public void onServiceDisconnected(ComponentName name) {
      ClipboardAccess owner = get();
      if (owner != null) owner.failed(Failure.TRANSIENT);
    }
  }

  private final Connection connection = new Connection(this);

  private void connected(IBinder binder) {
    if (closed || remote != null) return;
    if (!active()) {
      failed(Failure.MANAGER);
      return;
    }
    try {
      binder.linkToDeath(death, 0);
      remote = IClipAccess.Stub.asInterface(binder);
      remote.begin(events);
    } catch (RuntimeException | RemoteException unavailable) {
      failed(Failure.TRANSIENT);
    }
  }

  void start() {
    try {
      Shizuku.addBinderDeadListener(gone);
      BINDINGS.execute(() -> {
        if (closed) return;
        try {
          manager = Shizuku.getBinder();
          Failure issue = grant(manager, true);
          if (issue != null) {
            failLater(issue);
            return;
          }
          if (!active()) {
            failLater(Failure.MANAGER);
            return;
          }
          bindingRequested = true;
          Shizuku.bindUserService(args, connection);
        } catch (SecurityException denied) {
          failLater(Failure.DENIED);
        } catch (RuntimeException unavailable) {
          failLater(Failure.TRANSIENT);
        }
      });
      main.postDelayed(() -> { if (!ready) failed(Failure.TRANSIENT); }, 10000);
    } catch (RuntimeException unavailable) {
      failed(Failure.TRANSIENT);
    }
  }

  void cancelPendingWrite() {
    permit = null;
  }

  void apply(SyncLink sender, Wire channel, String text, long copied, long expires, long heldSince) {
    if (closed || !ready || remote == null) return;
    try {
      if (active()) {
        long token = ++nextToken;
        permit = new Permit(token, expires, sender, channel, heldSince > 0);
        remote.apply(text, copied, expires, codes, heldSince, token);
      } else failed(Failure.MANAGER);
    } catch (RuntimeException | RemoteException unavailable) {
      failed(Failure.TRANSIENT);
    }
  }

  private void failLater(Failure issue) {
    main.post(() -> failed(issue));
  }

  private void failed(Failure issue) {
    if (closed) return;
    if (manager != null && !active()) issue = Failure.MANAGER;
    close();
    listener.readerStatus(this, issue);
  }

  void close() {
    if (closed) return;
    closed = true;
    cancelStartup();
    connection.clear();
    cancelPendingWrite();
    main.removeCallbacksAndMessages(null);
    try { Shizuku.removeBinderDeadListener(gone); } catch (RuntimeException ignored) {}
    IClipAccess reader = remote;
    remote = null;
    if (reader != null) {
      // This remains reachable even when the Shizuku manager itself is gone.
      try { reader.end(); } catch (RuntimeException | RemoteException ignored) {}
      try { reader.asBinder().unlinkToDeath(death, 0); } catch (RuntimeException ignored) {}
    }
    BINDINGS.execute(() -> {
      if (!bindingRequested || !current(manager)) return;
      try { Shizuku.unbindUserService(args, connection, true); } catch (RuntimeException ignored) {}
    });
  }
}
