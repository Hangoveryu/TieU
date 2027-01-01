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
import java.util.concurrent.Executor;

/** Restricted to one phone. Only primitive aggregate snapshots cross the I/O boundary. */
final class TrialRecorder {
  private final AtomicFile file;
  private final Executor worker;
  private final Handler main;
  private final Runnable refresh;
  private TrialStats stats;
  private boolean failed, clearing;
  private long revision;

  TrialRecorder(Context context, Executor worker, Handler main, Runnable refresh) {
    file = new AtomicFile(new File(context.getNoBackupFilesDir(), "trial-counts"));
    this.worker = worker;
    this.main = main;
    this.refresh = refresh;
  }

  // Runs on the database worker before the paired state is published to main.
  void restore(boolean paired) {
    try {
      if (!paired) {
        if (!save(null)) main.post(() -> failed = true);
        return;
      }
      TrialStats.Snapshot saved;
      try (var in = new DataInputStream(file.openRead())) {
        saved = TrialStats.Snapshot.read(in);
        if (in.read() != -1) throw new IOException();
      }
      main.post(() -> {
        stats = new TrialStats(saved);
        if (saved.active()) checkpoint(SystemClock.elapsedRealtime());
      });
    } catch (FileNotFoundException absent) {
      // Absence is the default. Do not create anything on first launch.
      if (file.getBaseFile().exists()) main.post(() -> failed = true);
    } catch (IOException | RuntimeException corrupt) {
      // Never prevent synchronization or silently opt in after a damaged record.
      main.post(() -> failed = true);
    }
  }

  boolean failed() { return failed; }
  boolean clearing() { return clearing; }

  TrialStats.Snapshot snapshot() {
    return stats == null ? null : stats.snapshot(SystemClock.elapsedRealtime());
  }

  void enable(boolean running, boolean online, boolean watching) {
    if (stats != null || clearing || failed) return;
    stats = new TrialStats();
    long now = SystemClock.elapsedRealtime();
    stats.update(running, online, watching, now);
    checkpoint(now);
    refresh.run();
  }

  void update(boolean running, boolean online, boolean watching) {
    if (stats == null) return;
    long now = SystemClock.elapsedRealtime();
    if (stats.update(running, online, watching, now)) checkpoint(now);
  }

  void manualReaderChange() {
    if (stats != null) stats.manualReaderChange();
  }

  void stop(TrialStats.End reason) {
    if (stats == null) return;
    long now = SystemClock.elapsedRealtime();
    if (stats.stop(reason, now)) checkpoint(now);
  }

  void clear() {
    if (clearing || (stats == null && !failed)) return;
    stats = null;
    clearing = true;
    checkpoint(0);
    refresh.run();
  }

  private void checkpoint(long now) {
    long generation = ++revision;
    TrialStats.Snapshot data = stats == null ? null : stats.snapshot(now);
    worker.execute(() -> {
      boolean saveFailed = !save(data);
      main.post(() -> {
        if (revision != generation) return;
        boolean notify = failed != saveFailed || clearing;
        clearing = false;
        failed = saveFailed;
        if (notify) refresh.run();
      });
    });
  }

  private boolean save(TrialStats.Snapshot data) {
    FileOutputStream stream = null;
    try {
      if (data == null) {
        file.delete();
        File base = file.getBaseFile();
        return !base.exists() && !new File(base + ".bak").exists() && !new File(base + ".new").exists();
      }
      var bytes = new ByteArrayOutputStream(96);
      data.write(new DataOutputStream(bytes));
      stream = file.startWrite();
      bytes.writeTo(stream);
      file.finishWrite(stream);
      stream = null;
      // AtomicFile may report a failed rename only to the system log.
      try (var in = new DataInputStream(file.openRead())) {
        return data.equals(TrialStats.Snapshot.read(in)) && in.read() == -1;
      }
    } catch (IOException | RuntimeException unavailable) {
      if (stream != null) file.failWrite(stream);
      return false;
    }
  }
}
