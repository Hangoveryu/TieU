package dev.tieu.mobile;

/** Main-thread only. Holds no text, database handles, or connection credentials. */
final class UnlockCopy {
  final long copied, received, heldSince;
  long row;
  private long opened = -1;
  private boolean reading;

  UnlockCopy(long copied, long received, long heldSince) {
    this.copied = copied;
    this.received = received;
    this.heldSince = heldSince;
  }

  void open(long elapsed) {
    if (opened < 0) opened = elapsed;
  }

  static boolean recovering(long opened, long elapsed) {
    return opened >= 0 && elapsed >= opened && elapsed - opened < 15000;
  }

  boolean valid(long wall, long elapsed) {
    // Bound recovery after unlock, not the time the user spends away.
    return heldSince > 0 && elapsed >= heldSince && Freshness.recent(copied, received)
        && Math.abs((wall - received) - (elapsed - heldSince)) <= 500
        && (opened < 0 || recovering(opened, elapsed));
  }

  boolean beginRead() {
    if (opened < 0 || row <= 0 || reading) return false;
    reading = true;
    return true;
  }
}
