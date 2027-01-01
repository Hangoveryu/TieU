package dev.tieu.mobile;

/** Session-only phone copies. All access is serialized by the history executor. */
final class ReconnectCopy {
  // AUTOINCREMENT does not reuse the id of a deleted or replaced history row.
  // Never fall back to an earlier row when the most recent one disappears.
  record Local(long id, long copied, long saved, long elapsed) {}
  private long firstId = -1, firstWall, firstElapsed, greeting;
  private boolean resumed;

  void connected(boolean negotiated, Local latest, long connectedAt, long wall, long elapsed) {
    greeting = connectedAt;
    resumed = negotiated && firstId >= 0 && stable(wall, elapsed);
    if (!resumed) {
      // First connection after pairing, pause, process restart or a time jump:
      // the entire existing queue remains historical, including pending codes.
      firstId = latest == null ? 0 : latest.id;
      firstWall = wall;
      firstElapsed = elapsed;
    }
  }

  private boolean stable(long wall, long elapsed) {
    return elapsed >= firstElapsed && Math.abs((wall - firstWall) - (elapsed - firstElapsed)) <= 500;
  }

  boolean eligible(Local latest, long row, long copied, boolean queued, boolean historical,
      boolean remote, long now, long elapsed) {
    // A notification delivered across the handshake may enter the database
    // after its watermark. Compare its original system timestamp as well.
    return resumed && (queued || copied <= greeting) && !historical && !remote
        && latest != null && latest.id == row && row > firstId && latest.copied == copied
        && copied > firstWall && Freshness.recent(copied, latest.saved)
        && elapsed >= latest.elapsed && stable(latest.saved, latest.elapsed)
        && stable(now, elapsed) && Freshness.recent(copied, now);
  }
}
