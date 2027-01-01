package dev.tieu.mobile;

/** One short-lived fast retry on wake. All times include deep sleep. */
final class WakeRetry {
  private static final long COOLDOWN = 10000, WINDOW = 15000;
  private static final long OFFLINE_CADENCE = 3000;
  // Longer than both desktop read deadlines. Only discard an idle socket
  // between complete exchanges, never a handshake or an outstanding page.
  private static final long STALE = 35000;
  private long nextScreen, nextRetry, validUntil, pendingUntil, pendingSequence;

  // A PC may still be booting when the user copies a link. Shorten the
  // existing retry timer briefly, without adding any always-on wakeups.
  synchronized void outgoing(long now, long sequence) {
    if (sequence <= 0) return;
    pendingUntil = now + 90000;
    pendingSequence = sequence;
  }

  synchronized long backoff(long now, long regular) {
    return now < pendingUntil ? Math.min(regular, OFFLINE_CADENCE) : regular;
  }

  synchronized int connectTimeout(long now, boolean paired) {
    return paired && now < pendingUntil ? 2000 : 5000;
  }

  // Count time spent on an unreachable address against the retry period.
  // A late failure must still yield, and must never overlap another attempt.
  synchronized long afterFailure(long started, long now, long regular) {
    if (now >= pendingUntil) return regular;
    long spent = Math.max(0, now - started);
    return Math.min(regular, Math.max(500, OFFLINE_CADENCE - spent));
  }

  synchronized boolean request(long now, boolean locked) {
    if (locked) {
      if (now < nextScreen) return false;
      nextScreen = now + COOLDOWN;
    }
    // The connected flag may describe the socket from before sleep.
    // Keep this permit across a wake-up poll until it succeeds or fails.
    if (now >= nextRetry) validUntil = now + WINDOW;
    return true;
  }

  boolean screenOn(long now, boolean online) {
    // A real second screen-on can prompt a healthy connection even if
    // the special wake retry is cooling down. It does not extend the permit.
    return request(now, true) || online;
  }

  synchronized boolean stale(long now, long lastReply, boolean idle) {
    return idle && lastReply >= 0 && now - lastReply >= STALE && now < validUntil;
  }

  synchronized void succeeded(long acknowledged) {
    validUntil = 0;
    if (acknowledged >= pendingSequence) pendingUntil = pendingSequence = 0;
  }

  synchronized long delay(long now, long remaining, boolean prompted) {
    if (!prompted && now >= validUntil) return remaining;
    if (now < nextRetry) return Math.min(remaining, nextRetry - now);
    nextRetry = now + COOLDOWN;
    validUntil = 0;
    return 0;
  }
}
