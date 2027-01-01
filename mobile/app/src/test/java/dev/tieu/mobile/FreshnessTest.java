package dev.tieu.mobile;

import static org.junit.Assert.*;

import java.util.Arrays;
import java.util.Collections;
import java.util.List;
import org.junit.Test;

public class FreshnessTest {
  private static final long START = 100000;
  private static final List<Wire.Item> EMPTY = Collections.emptyList();
  private static Wire.Item item(long at) { return new Wire.Item(1, at, "sample", false); }
  private static Wire.Item old(long at) { return new Wire.Item(2, at, "history", true); }

  @Test public void reconnectDropsHistoryButAcceptsACopyAfterEnrollment() {
    Freshness guard = new Freshness(START);
    assertNull(guard.accept(START + 10, EMPTY, 1, item(START)));
    assertNull(guard.accept(START + 20, EMPTY, 1, old(START + 15)));
    Wire.Item copy = item(START + 1);
    assertSame(copy, new Freshness(START).accept(START + 10, EMPTY, 1, copy));
    assertNull(new Freshness(START + 10).accept(START + 20, EMPTY, 1, copy));
  }

  @Test public void crossingRequestsPreferLatestCopyAndDesktopWinsMillisecondTie() {
    for (long delta : new long[]{-1, 0, 1}) {
      Freshness guard = new Freshness(START);
      Wire.Item pc = item(START + 25);
      Wire.Item chosen = guard.accept(START + 40, List.of(item(START + 25 + delta)), 1, pc);
      assertSame(delta > 0 ? null : pc, chosen);
      assertNull(guard.accept(START + 50, EMPTY, 1, item(START + 24)));
    }
  }

  @Test public void fullPageWaitsEvenWhenNextPageIsEmpty() {
    Freshness guard = new Freshness(START);
    Wire.Item pc = item(START + 20);
    assertNull(guard.accept(START + 25, EMPTY, Wire.BATCH, pc));
    assertSame(pc, guard.accept(START + 40, EMPTY, 0, null));
    assertNull(guard.accept(START + 60, EMPTY, 0, null));
    Wire.Item next = item(START + 60);
    assertNull(guard.accept(START + 70, Collections.nCopies(Wire.BATCH, old(START + 65)), 1, next));
    assertNull(guard.accept(START + 90, List.of(item(START + 71)), 0, null));
  }

  @Test public void latestEligibleWinsAcrossPagesByEventTimeThenSequence() {
    Freshness guard = new Freshness(START);
    Wire.Item newer = new Wire.Item(2, START + 40, "second", false);
    Wire.Item equal = new Wire.Item(3, START + 40, "third", false);
    Wire.Item latest = null;
    for (Wire.Item copy : Arrays.asList(item(START + 30), newer, item(START + 20), old(START + 50)))
      latest = Freshness.newer(latest, copy);
    assertSame(newer, latest);
    assertNull(guard.accept(START + 55, EMPTY, Wire.BATCH, latest));
    assertSame(equal, guard.accept(START + 60, EMPTY, 2, equal));
    assertNull(guard.accept(START + 70, EMPTY, 1, item(START + 39)));
  }

  @Test public void noIdleOrDrainCooldownButStaleFutureAndExpiredBatchesStayInHistory() {
    Freshness guard = new Freshness(START);
    Wire.Item pc = item(START + 6500);
    assertSame(pc, guard.accept(START + 7000, List.of(old(START + 7000)), 1, pc));
    assertNull(guard.accept(START + 10000, EMPTY, 1, item(START + 10501)));
    assertNull(guard.accept(START + 10000, EMPTY, Wire.BATCH, item(START + 8000)));
    assertNull(guard.accept(START + 38001, EMPTY, 0, null));
    assertFalse(Freshness.recent(START, START + 30001));
    assertTrue(Freshness.recent(START, START + 30000));
  }

  @Test public void writeGuardRechecksTimingAndTheActualLocalCopy() {
    assertTrue(Freshness.canReplace(START, 0, START + 100, 500, 2000));
    assertTrue(Freshness.canReplace(START, START, START + 100, 1999, 2000));
    assertFalse(Freshness.canReplace(START, START + 1, START + 100, 1999, 2000));
    assertFalse(Freshness.canReplace(START, START - 1, START + 100, 2000, 2000));
    assertFalse(Freshness.canReplace(START, START - 1, START + 30001, 500, 1000));
    assertFalse(Freshness.canReplace(START, -1, START, 500, 1000));
    assertFalse(Freshness.canReplace(START, 0, START, 500, 2001));
  }

  private static Freshness.Session online() {
    var session = new Freshness.Session();
    session.connect(true, START, START + 10, 10);
    session.exchanged(true, START, START + 20, 20);
    return session;
  }

  @Test public void reconnectAdmitsOneEligibleCopyEvenAtGreetingThenLiveOnly() {
    Freshness guard = online().connect(true, START + 200, START + 210, 210);
    assertNull(guard.accept(START + 210, EMPTY, Wire.BATCH, old(START + 80)));
    Wire.Item copy = item(START + 180);
    assertSame(copy, guard.accept(START + 230, EMPTY, 1, copy));
    assertNull(guard.accept(START + 240, EMPTY, 1, item(START + 190)));
    Wire.Item live = item(START + 220);
    assertSame(live, guard.accept(START + 250, EMPTY, 1, live));
    guard = online().connect(true, START + 200, START + 210, 210);
    Wire.Item equal = item(START + 200);
    assertSame(equal, guard.accept(START + 210, EMPTY, 1, equal));
  }

  @Test public void firstConnectIncompleteExchangeDisableAndTimeJumpProtectPhone() {
    var session = new Freshness.Session();
    session.connect(true, START, START + 2, 2);
    Wire.Item queued = item(START + 40);
    assertNull(session.connect(true, START + 50, START + 60, 60)
        .accept(START + 70, EMPTY, 1, queued));
    assertNull(online().connect(true, START + 50, START + 60, 60)
        .accept(START + 70, EMPTY, 1, item(START)));
    assertNull(online().connect(true, START + 50, START + 60, 570)
        .accept(START + 70, EMPTY, 1, queued));
    session = online();
    assertNull(session.connect(false, START + 50, START + 60, 60)
        .accept(START + 70, EMPTY, 1, queued));
    session.exchanged(false, START + 50, START + 70, 70);
    assertNull(session.connect(true, START + 80, START + 90, 90)
        .accept(START + 100, EMPTY, 1, queued));
  }

  @Test public void historicalExpiredAndNewerLocalCopiesStillBlockAfterReconnect() {
    Wire.Item copy = item(START + 100);
    Freshness guard = online().connect(true, START + 200, START + 210, 210);
    assertNull(guard.accept(START + 230, EMPTY, 1, old(START + 120)));
    assertNull(guard.accept(START + 250, EMPTY, Wire.BATCH, copy));
    assertNull(guard.accept(START + 300, List.of(item(START + 101)), 0, null));
    assertEquals(Receipt.NEWER, guard.skipped());
    guard = online().connect(true, START + 200, START + 210, 210);
    assertNull(guard.accept(START + 30100, EMPTY, Wire.BATCH, copy));
    assertNull(guard.accept(START + 30101, EMPTY, 0, null));
    assertEquals(Receipt.HISTORY, guard.skipped());
    guard = online().connect(true, START + 200, START + 210, 210);
    assertSame(copy, guard.accept(START + 30100, EMPTY, 1, copy));
  }

  @Test public void aCommittedFullPageIsDistinguishableFromIdleOnDisconnect() {
    Freshness guard = new Freshness(START);
    assertNull(guard.accept(START + 10, EMPTY, Wire.BATCH, null));
    assertTrue(guard.awaitingPage());
    assertEquals(Receipt.NONE, guard.skipped());
    assertNull(guard.accept(START + 20, EMPTY, 0, null));
    assertFalse(guard.awaitingPage());
    assertEquals(Receipt.HISTORY, guard.skipped());
    assertNull(guard.accept(START + 30, EMPTY, 0, null));
    assertEquals(Receipt.NONE, guard.skipped());
  }
}
