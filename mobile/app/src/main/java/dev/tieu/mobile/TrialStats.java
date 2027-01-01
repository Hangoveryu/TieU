package dev.tieu.mobile;

import java.io.DataInput;
import java.io.DataOutput;
import java.io.IOException;

/** In-memory transitions only. No clipboard, device ID, network address or wall clock enters here. */
final class TrialStats {
  enum End { USER, TIMEOUT, INTERRUPTED }

  record Counts(long drops, long recoveries, long totalMs, long longestMs) {
    private static final Counts EMPTY = new Counts(0, 0, 0, 0);

    private void write(DataOutput out) throws IOException {
      out.writeLong(drops);
      out.writeLong(recoveries);
      out.writeLong(totalMs);
      out.writeLong(longestMs);
    }

    private static Counts read(DataInput in) throws IOException {
      Counts value = new Counts(in.readLong(), in.readLong(), in.readLong(), in.readLong());
      if (value.recoveries < 0 || value.drops < value.recoveries || value.longestMs < 0
          || value.totalMs < value.longestMs || (value.recoveries == 0 && value.totalMs != 0))
        throw new IOException();
      return value;
    }
  }

  record Snapshot(long runtimeMs, Counts network, Counts reader, long timeouts,
                  long interrupted, boolean active) {
    private static final int FORMAT = 1;

    void write(DataOutput out) throws IOException {
      out.writeInt(FORMAT);
      out.writeLong(runtimeMs);
      network.write(out);
      reader.write(out);
      out.writeLong(timeouts);
      out.writeLong(interrupted);
      out.writeBoolean(active);
    }

    static Snapshot read(DataInput in) throws IOException {
      if (in.readInt() != FORMAT) throw new IOException();
      long runtime = in.readLong();
      Counts net = Counts.read(in), reader = Counts.read(in);
      long timeouts = in.readLong(), interrupted = in.readLong();
      int active = in.readUnsignedByte();
      if (runtime < 0 || timeouts < 0 || interrupted < 0 || active > 1
          || net.totalMs > runtime || reader.totalMs > runtime) throw new IOException();
      return new Snapshot(runtime, net, reader, timeouts, interrupted, active == 1);
    }
  }

  private static final class Channel {
    Counts counts = Counts.EMPTY;
    boolean available;
    long lostAt = -1;

    void reset(boolean ready) {
      available = ready;
      lostAt = -1;
    }

    boolean change(boolean ready, long now) {
      if (ready == available) return false;
      available = ready;
      if (!ready) {
        lostAt = now;
        counts = new Counts(counts.drops + 1, counts.recoveries, counts.totalMs, counts.longestMs);
      } else if (lostAt >= 0) {
        long duration = Math.max(0, now - lostAt);
        counts = new Counts(counts.drops, counts.recoveries + 1, counts.totalMs + duration,
            Math.max(counts.longestMs, duration));
        lostAt = -1;
      }
      return true;
    }
  }

  private final Channel network = new Channel(), reader = new Channel();
  private long runtime, timeouts, interrupted;
  private long started = -1;

  TrialStats() {}

  TrialStats(Snapshot saved) {
    runtime = saved.runtimeMs;
    network.counts = saved.network;
    reader.counts = saved.reader;
    timeouts = saved.timeouts;
    // No timer survives process death. Only count the previously checkpointed time.
    interrupted = saved.interrupted + (saved.active ? 1 : 0);
  }

  boolean update(boolean running, boolean connected, boolean watching, long now) {
    if (!running) return stop(End.USER, now);
    if (started < 0) {
      started = now;
      network.reset(connected);
      reader.reset(watching);
      return true;
    }
    boolean netChanged = network.change(connected, now);
    return reader.change(watching, now) || netChanged;
  }

  // A user action or unavailable external service ends the automatic recovery window.
  void manualReaderChange() { reader.reset(false); }

  boolean stop(End reason, long now) {
    if (started < 0) return false;
    runtime += Math.max(0, now - started);
    started = -1;
    if (reason == End.TIMEOUT) timeouts++;
    if (reason == End.INTERRUPTED) interrupted++;
    return true;
  }

  Snapshot snapshot(long now) {
    long elapsed = started < 0 ? 0 : Math.max(0, now - started);
    return new Snapshot(runtime + elapsed, network.counts, reader.counts, timeouts,
        interrupted, started >= 0);
  }
}
