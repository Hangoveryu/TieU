package dev.tieu.mobile;

import java.util.List;

/** Orders live copies on the phone clock. One instance per authenticated connection. */
final class Freshness {
  private static final long MAX_AGE = 30000, SKEW = 500;
  private final long connectedAt;
  private long resumeAfter;
  private long newestLocal, newestDesktop;
  private Wire.Item pending;
  private boolean incoming;
  private Receipt skipped = Receipt.NONE;

  Freshness(long connectedAt) {
    this.connectedAt = connectedAt;
    resumeAfter = connectedAt;
  }

  // Scoped to one SyncLink. A greeting alone cannot turn a first connection
  // into a reconnect. Re-arm only after a complete, authenticated exchange.
  static final class Session {
    private long since, wall, elapsed;

    Freshness connect(boolean capable, long greeting, long now, long ticks) {
      Freshness next = new Freshness(greeting);
      if (capable && since > 0 && ticks >= elapsed
          && Math.abs((now - wall) - (ticks - elapsed)) <= SKEW) {
        next.resumeAfter = Math.min(since, greeting);
      } else {
        since = 0;
      }
      return next;
    }

    void exchanged(boolean capable, long greeting, long now, long ticks) {
      if (!capable || since > 0) return;
      since = greeting;
      wall = now;
      elapsed = ticks;
    }
  }

  Receipt skipped() { return skipped; }
  boolean awaitingPage() { return incoming; }

  static boolean recent(long copied, long now) {
    return copied > 0 && copied <= now + SKEW && copied >= now - MAX_AGE;
  }

  static Wire.Item newer(Wire.Item first, Wire.Item next) {
    if (next == null || next.historical) return first;
    if (first == null || next.createdAt > first.createdAt
        || (next.createdAt == first.createdAt && next.sequence > first.sequence)) return next;
    return first;
  }

  Wire.Item accept(long now, List<Wire.Item> outgoing, int incomingSize, Wire.Item received) {
    skipped = Receipt.NONE;
    incoming |= incomingSize != 0;
    for (Wire.Item item : outgoing) {
      if (!item.historical && recent(item.createdAt, now))
        newestLocal = Math.max(newestLocal, item.createdAt);
    }
    if (received != null && !received.historical) {
      // The desktop releases only its current copy. Consume this exception
      // once, even if that copy expired before the final page arrived.
      long after = resumeAfter;
      resumeAfter = connectedAt;
      if (received.createdAt > after && received.createdAt >= newestDesktop
          && recent(received.createdAt, now)) {
        pending = newer(pending, received);
        newestDesktop = received.createdAt;
      }
    }
    // The final empty page also flushes exact multiples of the page size.
    if (outgoing.size() == Wire.BATCH || incomingSize == Wire.BATCH) return null;
    Wire.Item winner = pending;
    pending = null;
    // Both peers prefer the desktop when timestamps match to the millisecond.
    boolean phoneNewer = winner != null && winner.createdAt < newestLocal;
    if (incoming && (winner == null || phoneNewer || !recent(winner.createdAt, now))) {
      skipped = phoneNewer ? Receipt.NEWER : Receipt.HISTORY;
      winner = null;
    }
    incoming = false;
    return winner;
  }

  static boolean canReplace(long copied, long localTime, long wall, long now, long expires) {
    return canReplace(copied, localTime, wall, now, expires, 0);
  }

  static boolean canReplace(long copied, long localTime, long wall, long now, long expires,
      long heldSince) {
    // Only an already accepted live copy can wait for unlock. Subtract that
    // wait for admission, never for comparison with a newer local clipboard.
    if (heldSince < 0 || heldSince > now) return false;
    long arrival = heldSince == 0 ? wall : wall - (now - heldSince);
    return recent(copied, arrival) && localTime >= 0 && localTime <= copied
        && now < expires && expires - now <= 1500;
  }
}
