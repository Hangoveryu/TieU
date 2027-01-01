package dev.tieu.mobile;

import android.content.Context;
import android.os.Handler;
import android.os.SystemClock;
import android.util.AtomicFile;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.File;
import java.io.FileNotFoundException;
import java.io.FileOutputStream;
import java.io.IOException;
import java.util.Arrays;
import java.util.concurrent.Executor;

/** Opt-in only. The existing database executor serializes all file operations.
 * A monitor protects the counters across the UI, store and network threads.
 * Disk I/O never holds that monitor. */
final class WeekRecorder {
  private final AtomicFile file;
  private final Executor worker;
  private final Handler main;
  private final Runnable refresh;
  private final Runnable flush = this::checkpoint;
  private WeekStats stats;
  private int[] published;
  private boolean failed, clearing, pending;
  private int savedMinute;
  private long revision;

  WeekRecorder(Context app, Executor worker, Handler main, Runnable refresh) {
    file = new AtomicFile(new File(app.getNoBackupFilesDir(), "sync-week"));
    this.worker = worker;
    this.main = main;
    this.refresh = refresh;
  }

  // Called before publishing the paired state. There is no automatic consent.
  void restore(boolean paired) {
    try {
      if (!paired) {
        resetForPairing();
        return;
      }
      try (var input = new DataInputStream(file.openRead())) {
        WeekStats previous = WeekStats.restore(input, System.currentTimeMillis(), SystemClock.elapsedRealtime());
        synchronized (this) {
          stats = previous;
          checkpoint(); // consume any unclean end once before forwarding counts
        }
      }
    } catch (FileNotFoundException absent) {
      if (file.getBaseFile().exists()) main.post(this::unavailable);
    } catch (IOException | RuntimeException damaged) {
      main.post(this::unavailable);
    }
  }

  // Serial worker only. Retry cleanup before a new pairing even if the last
  // unpair had a transient storage error. Never reuse the prior consent.
  boolean resetForPairing() {
    boolean erased = save(null);
    synchronized (this) {
      ++revision;
      main.removeCallbacks(flush);
      stats = null;
      published = null;
      failed = !erased;
      pending = clearing = false;
      return erased;
    }
  }

  private synchronized void unavailable() {
    failed = true;
    published = null;
    refresh.run();
  }

  synchronized boolean failed() { return failed; }
  synchronized boolean clearing() { return clearing; }

  synchronized void enable(boolean active, boolean online, boolean watching) {
    if (stats != null || failed || clearing) return;
    stats = new WeekStats(System.currentTimeMillis(), SystemClock.elapsedRealtime());
    stats.update(active, online, watching);
    checkpoint();
    refresh.run();
  }

  synchronized void clear() {
    if (clearing || (stats == null && !failed)) return;
    stats = null;
    published = null;
    clearing = true;
    checkpoint();
    refresh.run();
  }

  private boolean advance() {
    if (stats == null || failed) return false;
    boolean completed = stats.complete();
    stats.advance(System.currentTimeMillis(), SystemClock.elapsedRealtime());
    if (!completed && stats.complete()) {
      checkpoint();
      main.post(refresh);
    }
    return !stats.complete();
  }

  synchronized void update(boolean active, boolean online, boolean watching) {
    if (advance() && stats.update(active, online, watching)) schedule();
  }

  synchronized void manualReaderChange() {
    if (advance()) stats.manualReaderChange();
  }

  synchronized void stop(boolean manual) {
    if (advance() && stats.stop(manual)) checkpoint();
  }

  synchronized void count(WeekStats.Counter key, int count) {
    if (count > 0 && advance()) {
      stats.count(key, count);
      schedule();
    }
  }

  synchronized int[] snapshot() {
    advance();
    return stats == null ? null : stats.report();
  }

  // Called only on existing exchanges. No periodic alarm or polling task.
  synchronized int[] report() {
    boolean collecting = advance();
    if (stats == null || failed || !stats.sendable()) return null;
    if (collecting && stats.minutes() - savedMinute >= 15) schedule();
    // The peer only accepts nondecreasing counters. Never publish a value
    // that would vanish on a power loss before the coalesced save.
    return published;
  }

  private void schedule() {
    if (pending) return;
    pending = main.postDelayed(flush, 1500);
  }

  private synchronized void checkpoint() {
    main.removeCallbacks(flush);
    pending = false;
    long generation = ++revision;
    byte[] data = null;
    if (stats != null) {
      try {
        var buffer = new ByteArrayOutputStream(480);
        stats.write(new DataOutputStream(buffer));
        data = buffer.toByteArray();
        savedMinute = stats.minutes();
      } catch (IOException unavailable) {
        main.post(this::unavailable);
        return;
      }
    }
    byte[] snapshot = data;
    int[] report = stats == null ? null : stats.report();
    worker.execute(() -> {
      boolean saved = save(snapshot);
      main.post(() -> {
        synchronized (this) {
          if (revision != generation) return;
          boolean previousFailure = failed;
          clearing = false;
          failed = !saved;
          published = saved ? report : null;
          if (previousFailure != failed || snapshot == null) refresh.run();
        }
      });
    });
  }

  private boolean save(byte[] data) {
    FileOutputStream stream = null;
    try {
      if (data == null) {
        file.delete();
        File base = file.getBaseFile();
        for (File path : new File[]{base, new File(base + ".bak"), new File(base + ".new")}) {
          // A failed unlink must never leave readable consent from a previous
          // pairing. Invalidate any unexpected survivor before reporting error.
          if (path.exists()) {
            if (!path.getCanonicalFile().equals(path.getAbsoluteFile())) return false;
            try (var cleared = new FileOutputStream(path, false)) { cleared.getFD().sync(); }
            if (!path.delete()) return false;
          }
        }
        return true;
      }
      stream = file.startWrite();
      stream.write(data);
      file.finishWrite(stream);
      stream = null;
      try (var in = new DataInputStream(file.openRead())) {
        byte[] stored = new byte[data.length];
        in.readFully(stored);
        return in.read() == -1 && Arrays.equals(data, stored);
      }
    } catch (IOException | RuntimeException unavailable) {
      if (stream != null) {
        try { file.failWrite(stream); } catch (RuntimeException ignored) {}
      }
      return false;
    }
  }
}
