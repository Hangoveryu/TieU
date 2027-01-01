package dev.tieu.mobile;

import java.util.concurrent.TimeUnit;
import java.util.function.BooleanSupplier;

/** Revocable eligibility for one reader change. No clipboard body or durable permission. */
final class StartupCopy {
  private static final long READ_BUDGET = TimeUnit.SECONDS.toNanos(1);
  private volatile BooleanSupplier grant;
  private volatile boolean checking;
  private long readStarted;

  StartupCopy(BooleanSupplier grant) { this.grant = grant; }

  // While the system is classifying a new clip, fail closed. Some devices
  // notify twice for a single timestamp, once more after text classification.
  synchronized void beginRead() {
    if (!checking) readStarted = System.nanoTime();
    checking = true;
  }

  synchronized void ignored(boolean duplicate) {
    if (!duplicate || (checking && System.nanoTime() - readStarted >= READ_BUDGET)) grant = null;
    checking = false;
    notifyAll();
  }

  synchronized void cancel() {
    grant = null;
    notifyAll();
  }

  // A probe conveys neither content nor delivery. Preserve the candidate
  // during classification until the network worker can check the result.
  boolean canProbe() { return grant != null; }
  boolean current() { return canProbe() && !checking; }

  // Network worker only. Do not stall the reader callback, database or UI.
  // A duplicate can also arrive during the permission call. Both waits
  // share one deadline, and Binder never runs inside the monitor.
  boolean authorized() {
    long start = System.nanoTime();
    if (!settled(start)) return false;
    BooleanSupplier check = grant;
    return check != null && check.getAsBoolean() && settled(start) && grant == check && !checking;
  }

  private synchronized boolean settled(long start) {
    while (checking && grant != null) {
      long now = System.nanoTime();
      long remaining = READ_BUDGET - Math.max(now - start, now - readStarted);
      if (remaining <= 0) {
        cancel();
        return false;
      }
      try {
        TimeUnit.NANOSECONDS.timedWait(this, remaining);
      } catch (InterruptedException interrupted) {
        Thread.currentThread().interrupt();
        cancel();
        return false;
      }
    }
    return grant != null;
  }

  // An old copy can qualify only while it is still the exact unsent tail of
  // the same automatic capture. Measure delay to *capture*, not time offline.
  boolean eligible(ReconnectCopy.Local latest, long row, long copied, long sequence, long watermark,
      long greeting, boolean historical, boolean remote, boolean code, long now, long elapsed) {
    return canProbe() && !historical && !remote && !code && sequence > 0 && sequence == watermark
        && latest != null && latest.id() == row && latest.copied() == copied && copied <= greeting
        && Freshness.recent(copied, latest.saved()) && elapsed >= latest.elapsed()
        && Math.abs((now - latest.saved()) - (elapsed - latest.elapsed())) <= 500;
  }
}
