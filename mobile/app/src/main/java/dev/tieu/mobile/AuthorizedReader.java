package dev.tieu.mobile;

import android.content.ClipDescription;
import android.content.ClipboardManager;
import android.content.Context;
import android.content.ContextWrapper;
import android.os.Handler;
import android.os.Looper;
import android.os.Process;
import android.os.RemoteException;
import android.os.SystemClock;

/** Explicitly bound, non-daemon Shizuku user service. No sockets, disk or UI. */
public final class AuthorizedReader extends IClipAccess.Stub
    implements ClipboardManager.OnPrimaryClipChangedListener {
  private final Context app;
  private final Handler main = new Handler(Looper.getMainLooper());
  private final Runnable unused = this::destroy;
  private static final long READ_TIMEOUT = 1000;
  private final Runnable readTimeout = this::destroy;
  private Context owner;
  private ClipboardManager manager;
  private volatile IClipEvents client;
  private volatile boolean closed;
  private long lastSeen, started;
  private long lastChange, lastInteractiveChange;
  private String lastWriteTag;
  private long lastWriteStamp, lastWriteCopy;
  private Runnable afterCapture;
  private long ticket, requestedAt;
  private boolean waiting;

  public AuthorizedReader(Context context) {
    app = context;
    main.postDelayed(unused, 15000);
  }

  private boolean valid() {
    return !closed && getCallingUid() == app.getApplicationInfo().uid && Process.myUid() == 2000;
  }

  @Override public synchronized void begin(IClipEvents recipient) {
    if (!valid() || client != null || recipient == null) return;
    try {
      recipient.asBinder().linkToDeath(this::destroy, 0);
      client = recipient;
      main.post(this::register);
    } catch (RemoteException disconnected) {
      destroy();
    }
  }

  private void register() {
    if (closed) return;
    try {
      Context shell = app.createPackageContext("com.android.shell", 0);
      if (shell.getApplicationInfo().uid != Process.myUid() || !"com.android.shell".equals(shell.getPackageName()))
        throw new SecurityException();
      owner = shell;
      manager = clipboardForService(shell);
      manager.addPrimaryClipChangedListener(this);
      lastChange = started = System.currentTimeMillis();
      main.removeCallbacks(unused);
      client.ready(true);
    } catch (Exception | LinkageError unavailable) {
      try { client.ready(false); } catch (RemoteException ignored) {}
      destroy();
    }
  }

  private ClipboardManager clipboardForService(Context shell) throws ReflectiveOperationException {
    if (shell.getPackageName().equals(shell.getOpPackageName())) {
      return shell.getSystemService(ClipboardManager.class);
    }
    // Some framework versions keep the host AppOps name. Bind this one
    // manager to the already verified shell UID. Incompatible devices fail closed.
    Context verified = new ContextWrapper(shell) {
      @Override public String getOpPackageName() { return getPackageName(); }
    };
    return ClipboardManager.class.getConstructor(Context.class, Handler.class)
        .newInstance(verified, main);
  }

  @Override public void onPrimaryClipChanged() {
    lastChange = System.currentTimeMillis();
    // Ask the owner of this exact binding before accessing even the description.
    // Two one-way calls keep both loopers responsive if the other process stalls.
    main.removeCallbacks(readTimeout);
    waiting = false;
    try {
      if (closed) return;
      if (!Clips.interactive(owner)) {
        client.readSkipped(false);
        return;
      }
      lastInteractiveChange = lastChange;
      waiting = true;
      requestedAt = SystemClock.elapsedRealtime();
      main.postDelayed(readTimeout, READ_TIMEOUT);
      client.requestRead(++ticket);
    } catch (RemoteException | RuntimeException unavailable) {
      destroy();
    }
  }

  @Override public void allowRead(long approved, boolean codes) {
    if (valid()) main.post(() -> {
      capture(approved, codes);
      // Give a new local copy its normal history/queue path before replacing
      // it. Multiple arriving updates coalesce while authorization is pending.
      if (!waiting && afterCapture != null) {
        Runnable queued = afterCapture;
        afterCapture = null;
        if (!closed) queued.run();
      }
    });
  }

  private void capture(long approved, boolean codes) {
    if (closed || !waiting || ticket != approved) return;
    main.removeCallbacks(readTimeout);
    waiting = false;
    if (SystemClock.elapsedRealtime() - requestedAt >= READ_TIMEOUT) {
      destroy();
      return;
    }
    boolean delivered = false, duplicate = false;
    try {
      if (closed || !Clips.interactive(owner)) return;
      ClipDescription description = manager.getPrimaryClipDescription();
      if (!Clips.allowed(description, false)) return;
      long stamp = description.getTimestamp();
      if (closed || stamp < started || stamp > lastChange + 500) return;
      if (stamp == lastSeen) {
        duplicate = true;
        return;
      }
      String text = Clips.read(manager, false, stamp, codes);
      if (text == null || closed || !Clips.interactive(owner)) return;
      lastSeen = stamp;
      client.captured(text, stamp);
      delivered = true;
    } catch (SecurityException | RemoteException denied) {
      destroy();
    } catch (RuntimeException malformed) {
      // Ignore malformed clipboard metadata. Never log a clipboard value.
    } finally {
      if (!delivered && !closed) {
        try { client.readSkipped(duplicate); }
        catch (RemoteException | RuntimeException disconnected) { destroy(); }
      }
    }
  }

  @Override public void apply(String text, long copied, long expires, boolean codes,
      long heldSince, long token) {
    if (!valid() || client == null) return;
    main.post(() -> {
      if (closed) return;
      if (waiting) afterCapture = () -> replace(text, copied, expires, codes, heldSince, token);
      else replace(text, copied, expires, codes, heldSince, token);
    });
  }

  private void replace(String text, long copied, long expires, boolean codes, long heldSince, long token) {
    boolean attempted = false, confirmed = false;
    int reason = IClipEvents.UNAVAILABLE;
    try {
      if (closed || manager == null) return;
      if (SystemClock.elapsedRealtime() >= expires) { reason = IClipEvents.EXPIRED; return; }
      if (!TextPolicy.allow(text)) return;
      if (!Clips.interactive(owner)) { reason = IClipEvents.LOCKED; return; }
      if (!client.mayWrite(token)) return;
      ClipDescription before = manager.getPrimaryClipDescription();
      if (!Clips.replaceable(manager, before, codes)) { reason = IClipEvents.PROTECTED_CLIP; return; }
      // The OS timestamps a write on arrival. For our own last write only,
      // compare using the original copy time rather than the delivery time.
      // Reader registration and automatic expiry during sleep are not user
      // copies. A clear after unlock still takes precedence over a held item.
      long emptyAt = heldSince > 0 ? lastInteractiveChange : lastChange;
      long stamp = before == null ? emptyAt : before.getTimestamp();
      long local = stamp == lastWriteStamp && Clips.isWrite(before, lastWriteTag) ? lastWriteCopy : stamp;
      if (!Freshness.canReplace(copied, local, System.currentTimeMillis(),
          SystemClock.elapsedRealtime(), expires, heldSince)) {
        reason = local > copied ? IClipEvents.NEWER_CLIP : IClipEvents.EXPIRED;
        return;
      }
      String tag = java.util.UUID.randomUUID().toString();
      if (closed || !client.mayWrite(token)) return;
      if (!Clips.interactive(owner)) { reason = IClipEvents.LOCKED; return; }
      // Android has no compare-and-swap. Recheck after crossing both binders.
      ClipDescription latest = manager.getPrimaryClipDescription();
      if (closed) return;
      if (!Clips.sameVersion(before, latest) || (latest == null && manager.hasPrimaryClip())) {
        reason = IClipEvents.NEWER_CLIP;
        return;
      }
      if (!Freshness.canReplace(copied, local, System.currentTimeMillis(),
          SystemClock.elapsedRealtime(), expires, heldSince)) { reason = IClipEvents.EXPIRED; return; }
      attempted = true;
      Clips.write(manager, text, tag);
      ClipDescription written = manager.getPrimaryClipDescription();
      if (Clips.isWrite(written, tag)) {
        confirmed = true;
        lastWriteTag = tag;
        lastWriteStamp = written.getTimestamp();
        lastWriteCopy = copied;
      }
    } catch (RemoteException disconnected) {
      destroy();
    } catch (RuntimeException unavailable) {
      // Keep the received item in history, with no retry against a future copy.
      attempted = true;
    } finally {
      // Confirm only the tag already checked for echo suppression. This receipt
      // never re-reads clipboard data and cannot authorize another write.
      if (!closed) {
        try {
          if (attempted) client.writeResult(token, true, confirmed);
          else client.writeSkipped(token, reason);
        }
        catch (RemoteException | RuntimeException ignored) {}
      }
    }
  }

  // Keep Shizuku's reserved destroy transaction independent of our one-way stop.
  @Override public void end() {
    if (valid()) destroy();
  }

  @Override public synchronized void destroy() {
    if (closed) return;
    closed = true;
    main.removeCallbacksAndMessages(null);
    main.post(() -> {
      try { if (manager != null) manager.removePrimaryClipChangedListener(this); }
      catch (RuntimeException unavailable) {}
      System.exit(0);
    });
  }
}
