package dev.tieu.mobile;

import static org.junit.Assert.*;

import org.junit.Test;

/** Synthetic timestamps and permissions only. */
public final class StartupCopyTest {
  private static final long COPIED = 1_790_000_000_000L;
  private static final long OFFLINE = 5L * 86400000;
  private static final long NOW = COPIED + OFFLINE;
  private static final long TICKS = 2000 + OFFLINE;
  private final ReconnectCopy.Local latest = new ReconnectCopy.Local(63, COPIED, COPIED + 75, 2075);
  private final StartupCopy candidate = new StartupCopy(() -> true);

  private boolean eligible(ReconnectCopy.Local fromReader, long wall, long elapsed) {
    return candidate.eligible(fromReader, 63, COPIED, 25, 25, NOW - 5,
        false, false, false, wall, elapsed);
  }

  @Test public void ordinaryCaptureMayWaitButAnOldClipboardReadCannotBecomeNew() {
    assertTrue(eligible(latest, NOW, TICKS));
    assertFalse(eligible(new ReconnectCopy.Local(63, COPIED, NOW, TICKS), NOW, TICKS));
    assertFalse(eligible(new ReconnectCopy.Local(63, COPIED, COPIED - 501, 1499), NOW, TICKS));
    assertFalse(candidate.eligible(latest, 63, COPIED, 25, 25, COPIED - 1,
        false, false, false, NOW, TICKS));
  }

  @Test public void timestampRowAndQueueTailMustAllMatch() {
    assertFalse(eligible(null, NOW, TICKS));
    assertFalse(eligible(new ReconnectCopy.Local(64, COPIED, COPIED + 75, 2075), NOW, TICKS));
    assertFalse(eligible(new ReconnectCopy.Local(63, COPIED + 1, COPIED + 75, 2075), NOW, TICKS));
    for (long seq : new long[]{0, 24, 26})
      assertFalse(candidate.eligible(latest, 63, COPIED, seq, 25, NOW,
          false, false, false, NOW, TICKS));
    for (int mask = 1; mask < 8; mask++)
      assertFalse(candidate.eligible(latest, 63, COPIED, 25, 25, NOW,
          (mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0, NOW, TICKS));
  }

  @Test public void clockChangesAndElapsedResetFailClosed() {
    assertTrue(eligible(latest, NOW - 500, TICKS));
    assertTrue(eligible(latest, NOW + 500, TICKS));
    assertFalse(eligible(latest, NOW - 501, TICKS));
    assertFalse(eligible(latest, NOW + 501, TICKS));
    assertFalse(eligible(latest, COPIED, 2000));
  }

  @Test public void readerReclassificationDiffersFromBlockedOrClearedCopy() {
    candidate.beginRead();
    assertFalse(candidate.current());
    assertTrue(candidate.canProbe());
    assertTrue(eligible(latest, NOW, TICKS));
    candidate.ignored(true);
    assertTrue(candidate.authorized());
    assertTrue(eligible(latest, NOW, TICKS));
    candidate.beginRead();
    candidate.ignored(false);
    assertFalse(candidate.authorized());
    candidate.ignored(true);
    assertFalse(eligible(latest, NOW, TICKS));
  }

  @Test public void cancellationWinsEvenDuringFinalPermissionCheck() {
    assertFalse(new StartupCopy(() -> false).authorized());
    StartupCopy[] current = new StartupCopy[1];
    current[0] = new StartupCopy(() -> { current[0].cancel(); return true; });
    assertFalse(current[0].authorized());
    candidate.cancel();
    assertFalse(candidate.authorized());
    assertFalse(eligible(latest, NOW, TICKS));
  }

  @Test(timeout = 5000) public void unresolvedNotificationCannotBeRevivedByLateDuplicate() {
    candidate.beginRead();
    assertFalse(candidate.authorized());
    candidate.ignored(true);
    assertFalse(candidate.canProbe());
    assertFalse(candidate.authorized());
  }
}
