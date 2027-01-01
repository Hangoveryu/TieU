package dev.tieu.mobile;

import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;

/** Fixed-size daily aggregates. No queue rows, copy times or free-form fields. */
final class WeekStats {
  static final int DAY = 86_400_000, WINDOW = 7 * DAY;
  static final int MINUTE = 60_000;
  private static final int FORMAT = 0x54555701; // TUW1
  private static final int LIMIT = 1_000_000_000;
  private static final int WIDTH = 16;
  // This order is also the wire layout. First three values are milliseconds on
  // disk, whole seconds on the wire. A restored process never inherits a timer.
  enum Counter {
    RUNNING, CONNECTED, READING, DISCONNECT, RECONNECT, READER_LOST, READER_RECOVERED,
    CAPTURED, RECEIVED, WRITTEN, UNLOCK_WRITTEN, SKIPPED, UNCONFIRMED, PAUSE, INTERRUPTED, HELD
  }

  private final int[] counts = new int[7 * WIDTH];
  final long start;
  private long age, lastElapsed;
  private boolean running, online, reading, disconnected, lost;
  private int[] cached;

  WeekStats(long start, long elapsed) {
    this.start = start;
    lastElapsed = elapsed;
  }

  boolean complete() { return age >= WINDOW; }
  boolean sendable() { return age < WINDOW + 2L * DAY; }
  int minutes() { return (int) (Math.min(WINDOW, age) / MINUTE); }

  // Count only active monotonic time, including deep sleep. A wall clock jump
  // may shorten the window, but cannot grant more time or fabricate uptime.
  void advance(long wall, long elapsed) {
    long previous = age;
    long duration = Math.max(0, elapsed - lastElapsed);
    age = Math.max(wall - start, previous + duration);
    lastElapsed = elapsed;
    if (previous >= WINDOW) return;
    if (running) {
      long end = Math.min(WINDOW, previous + duration);
      while (previous < end) {
        int day = (int) (previous / DAY);
        int interval = (int) (Math.min(end, (day + 1L) * DAY) - previous);
        // A reboot can move the wall clock backwards within the saved minute.
        // Avoid double-counting the same partial minute past a day's capacity.
        int credit = Math.min(interval, DAY - counts[day * WIDTH]);
        counts[day * WIDTH] += credit;
        if (online) counts[day * WIDTH + 1] += credit;
        if (reading) counts[day * WIDTH + 2] += credit;
        previous += interval;
      }
    }
    if (complete()) running = false;
  }

  private void add(Counter key, int amount) {
    if (complete() || amount <= 0) return;
    int index = (int) (age / DAY) * WIDTH + key.ordinal();
    counts[index] += Math.min(amount, LIMIT - counts[index]);
    cached = null;
  }

  void count(Counter key, int amount) {
    if (running) add(key, amount);
  }

  boolean update(boolean active, boolean connected, boolean watching) {
    if (complete()) return false;
    if (!active) return stop(false);
    if (running && connected == online && reading == watching) return false;
    if (running) {
      if (online && !connected) {
        add(Counter.DISCONNECT, 1);
        disconnected = true;
      } else if (connected && disconnected) {
        add(Counter.RECONNECT, 1);
        disconnected = false;
      }
      if (reading && !watching) {
        add(Counter.READER_LOST, 1);
        lost = true;
      } else if (watching && lost) {
        add(Counter.READER_RECOVERED, 1);
        lost = false;
      }
    }
    running = true;
    online = connected;
    reading = watching;
    return true;
  }

  void manualReaderChange() { reading = lost = false; }

  boolean stop(boolean manual) {
    if (!running) return false;
    add(manual ? Counter.PAUSE : Counter.INTERRUPTED, 1);
    running = online = reading = lost = disconnected = false;
    return true;
  }

  // Frozen snapshots. Results are reused for idle exchanges within a minute.
  int[] report() {
    if (cached != null && cached[1] == minutes()) return cached;
    int[] values = new int[2 + counts.length];
    values[0] = (int) (start / MINUTE);
    values[1] = minutes();
    for (int i = 0; i < counts.length; i++)
      values[i + 2] = i % WIDTH < 3 ? counts[i] / 1000 : counts[i];
    return cached = values;
  }

  static long total(int[] report, Counter counter) {
    long sum = 0;
    for (int i = 2 + counter.ordinal(); i < report.length; i += WIDTH) sum += report[i];
    return sum;
  }

  void write(DataOutputStream out) throws IOException {
    out.writeInt(FORMAT);
    out.writeLong(start);
    out.writeInt(minutes());
    out.writeBoolean(running);
    for (int value : counts) out.writeInt(value);
  }

  static WeekStats restore(DataInputStream in, long wall, long elapsed) throws IOException {
    if (in.readInt() != FORMAT) throw new IOException();
    long start = in.readLong();
    int minutes = in.readInt(), active = in.readUnsignedByte();
    if (start < MINUTE || start / MINUTE > LIMIT || minutes < 0 || minutes > WINDOW / MINUTE
        || active > 1 || (minutes == WINDOW / MINUTE && active != 0)
        || wall < start + (long) minutes * MINUTE) throw new IOException();
    WeekStats result = new WeekStats(start, elapsed);
    for (int i = 0; i < result.counts.length; i++) {
      int value = in.readInt(), field = i % WIDTH;
      if (value < 0 || value > LIMIT || (field == 0 && value > DAY)
          || ((field == 1 || field == 2) && value > result.counts[i - field])
          || (value > 0 && i / WIDTH > minutes / (DAY / MINUTE))) throw new IOException();
      result.counts[i] = value;
    }
    if (in.read() != -1) throw new IOException();
    result.age = wall - start;
    if (active != 0) result.add(Counter.INTERRUPTED, 1);
    return result;
  }
}
