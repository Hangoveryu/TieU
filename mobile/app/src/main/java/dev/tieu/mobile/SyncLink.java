package dev.tieu.mobile;

import android.os.SystemClock;
import java.io.IOException;
import java.util.concurrent.Callable;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.ExecutionException;

/** Network waits never block UI or local history access. No timers survive a stopped session. */
final class SyncLink implements Runnable {
  enum Transfer { NONE, SENT, RECEIVED }

  static Transfer transfer(boolean incoming, long firstOutgoing, long acknowledged) {
    if (incoming) return Transfer.RECEIVED;
    return firstOutgoing > 0 && acknowledged >= firstOutgoing ? Transfer.SENT : Transfer.NONE;
  }

  interface Listener {
    void status(SyncLink link, boolean online, String issue, SyncStore.Info info, Transfer transfer);
    void received(SyncLink link, Wire connection, String text, long copied, long expires);
    void historyOnly(SyncLink link, Receipt reason);
    void failed(SyncLink link, String issue);
  }

  private final SyncStore store;
  private final ExecutorService db;
  private final Listener listener;
  private final WeekRecorder week;
  private volatile Wire active;
  private volatile boolean stopped;
  private volatile boolean online;
  private volatile long policyRevision;
  private boolean dirty;
  private boolean reconnect;
  private final WakeRetry wake = new WakeRetry();

  SyncLink(SyncStore store, ExecutorService db, Listener listener, WeekRecorder week) {
    this.store = store;
    this.db = db;
    this.listener = listener;
    this.week = week;
  }

  synchronized void prompt() {
    dirty = true;
    if (!stopped && !online) reconnect = true;
    notifyAll();
  }

  synchronized void screenOn() {
    // Warm the existing network session only. No reader or clipboard access.
    if (stopped || !wake.screenOn(SystemClock.elapsedRealtime(), online)) return;
    dirty = true;
    notifyAll();
  }

  void copyQueued(long sequence) {
    // The last healthy socket may already be gone. Arm the failure path
    // before the serial store worker can hand this row to the network.
    if (!stopped && sequence > 0) wake.outgoing(SystemClock.elapsedRealtime(), sequence);
  }

  synchronized void unlocked() {
    if (stopped) return;
    wake.request(SystemClock.elapsedRealtime(), false);
    prompt();
  }

  boolean live() { return !stopped && online; }
  boolean running() { return !stopped; }
  boolean live(Wire connection) { return live() && connection != null && connection == active; }
  boolean supportsCodes() {
    Wire wire = active;
    return live() && wire != null && wire.supportsCodes();
  }

  // Invalidate a prepared batch even if the user immediately opts back in.
  // The serial database worker will remove pending code references before
  // the next prepare. Bytes already handed to the socket cannot be recalled.
  void revokeCodes() {
    policyRevision++;
    // Do not send a final empty page that could commit a held code after
    // consent changes. Already transmitted or committed items cannot be recalled.
    Wire connection = active;
    if (connection != null && online) connection.close();
  }

  void stop() {
    stopped = true;
    prompt();
    Wire wire = active;
    if (wire != null) wire.close();
  }

  private synchronized void pause(long ms, boolean interruptible) throws InterruptedException {
    long start = SystemClock.elapsedRealtime();
    long until = start + (interruptible ? ms : wake.backoff(start, ms));
    while (!stopped && !(dirty && interruptible)) {
      long now = SystemClock.elapsedRealtime();
      if (!interruptible) until = Math.min(until, now + wake.backoff(now, until - now));
      ms = until - now;
      if (!interruptible && ms > 0) ms = wake.delay(now, ms, reconnect);
      if (ms <= 0) break;
      wait(ms);
    }
    dirty = false;
    reconnect = false;
  }

  private <T> T local(Callable<T> task) throws InterruptedException, ExecutionException {
    if (stopped) throw new InterruptedException();
    return db.submit(() -> {
      if (stopped) throw new InterruptedException();
      return task.call();
    }).get();
  }

  @Override public void run() {
    try {
      Peer target = local(store::peer);
      ReconnectCopy session = new ReconnectCopy();
      Freshness.Session downlink = new Freshness.Session();
      int backoff = 1;
      while (!stopped) {
        Freshness fresh = null;
        long attempt = SystemClock.elapsedRealtime();
        try (Wire wire = new Wire(target)) {
          active = wire;
          if (stopped) return;
          Peer confirmed = wire.connect(wake.connectTimeout(attempt, target.invitation == null));
          if (target.invitation != null) {
            local(() -> {
              store.confirm(confirmed);
              return null;
            });
          }
          target = confirmed;
          fresh = downlink.connect(wire.hasWeekProtocol(), wire.connectedAt(),
              System.currentTimeMillis(), SystemClock.elapsedRealtime());
          long watermark = local(() -> store.connected(wire, session));
          if (wire.canProbeStartup() && local(() -> store.startupQueued(watermark))) wire.probeStartup();
          online = true;
          listener.status(this, true, "", local(store::info), Transfer.NONE);
          int idle = 0;
          int stalled = 0;
          long lastReply = -1;
          while (!stopped) {
            if (wake.stale(SystemClock.elapsedRealtime(), lastReply, idle > 0 && !fresh.awaitingPage()))
              throw new IOException();
            long revision = policyRevision;
            long startup = wire.startupGreeting();
            SyncStore.Request request = local(() -> store.prepare(watermark, session, startup));
            if (stopped) return;
            if (revision != policyRevision) continue;
            Wire.Batch batch = wire.exchange(request.cursor(), request.outgoing(), week);
            long elapsed = SystemClock.elapsedRealtime();
            lastReply = elapsed;
            wake.succeeded(batch.after);
            long wall = System.currentTimeMillis();
            boolean changed = !batch.items.isEmpty() || !request.outgoing().isEmpty();
            Wire.Item candidate = changed ? local(() -> store.merge(request, batch)) : null;
            downlink.exchanged(wire.hasWeekProtocol(), wire.connectedAt(), wall, elapsed);
            boolean pending = !request.outgoing().isEmpty()
                && request.outgoing().get(request.outgoing().size() - 1).sequence > batch.after;
            Wire.Item latest = fresh.accept(wall, request.outgoing(), batch.items.size(), candidate);
            if (latest != null) listener.received(this, wire, latest.text, latest.createdAt, elapsed + 1500);
            else if (fresh.skipped() != Receipt.NONE) listener.historyOnly(this, fresh.skipped());
            if (changed) {
              long first = request.outgoing().isEmpty() ? 0 : request.outgoing().get(0).sequence;
              listener.status(this, true, "", local(store::info),
                  transfer(!batch.items.isEmpty(), first, batch.after));
            }
            backoff = 1;
            if (pending && ++stalled > 3) throw new IOException();
            if (!pending) stalled = 0;
            idle = changed ? 0 : Math.min(idle + 1, 4);
            // Flush an acknowledgement promptly. Suppress tight retries when the peer did not commit.
            pause(pending ? 1000 : changed ? 50 : idle < 4 ? 1000 : 3500, true);
          }
        } catch (Wire.BadClock clocks) {
          listener.failed(this, "两端时间相差过大，请校准系统时间后再连接");
          return;
        } catch (Wire.Rejected rejected) {
          online = false;
          listener.failed(this, "配对已失效，请解除后重新扫码");
          return;
        } catch (IOException network) {
          online = false;
          if (stopped) return;
          // The full page and cursor are already committed. Never guess that
          // it ended the queue if the socket died before its next response.
          if (fresh != null && fresh.awaitingPage()) listener.historyOnly(this, Receipt.DISCONNECTED);
          listener.status(this, false, "等待电脑连接，稍后自动重试", null, Transfer.NONE);
          long delay = wake.afterFailure(attempt, SystemClock.elapsedRealtime(), backoff * 1000L);
          pause(delay, false);
          backoff = Math.min(backoff * 2, 30);
        } finally {
          online = false;
          active = null;
        }
      }
    } catch (InterruptedException interrupted) {
      Thread.currentThread().interrupt();
    } catch (ExecutionException | RuntimeException error) {
      if (!stopped) listener.failed(this, "无法读取本机数据，已暂停同步");
    }
  }
}
