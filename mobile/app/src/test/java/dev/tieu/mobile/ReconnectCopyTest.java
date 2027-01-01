package dev.tieu.mobile;

import static org.junit.Assert.*;

import org.junit.Test;

public final class ReconnectCopyTest {
  private static final long START = 1_790_000_000_000L;
  private final ReconnectCopy session = new ReconnectCopy();
  private final ReconnectCopy.Local copy = new ReconnectCopy.Local(5, START + 100, START + 110, 110);

  private void connect() {
    session.connected(true, null, START - 10, START, 0);
    session.connected(true, copy, START + 200, START + 210, 210);
  }

  private boolean allowed(long age) {
    return session.eligible(copy, 5, copy.copied(), true, false, false,
        copy.copied() + age, 100 + age);
  }

  @Test public void firstConnectAndRestartsNeverPromoteAnExistingQueue() {
    session.connected(true, copy, START, START + 120, 120);
    assertFalse(allowed(50));
    session.connected(true, copy, START + 200, START + 210, 210);
    assertFalse(allowed(200));
  }

  @Test public void reconnectOnlyAdmitsLastExactRowWithinThirtySeconds() {
    connect();
    assertTrue(allowed(30000));
    assertFalse(allowed(30001));
    long now = START + 300;
    assertFalse(session.eligible(copy, 4, copy.copied(), true, false, false, now, 300));
    assertFalse(session.eligible(copy, 5, copy.copied() - 1, true, false, false, now, 300));
    assertFalse(session.eligible(copy, 5, copy.copied(), true, true, false, now, 300));
    assertFalse(session.eligible(copy, 5, copy.copied(), true, false, true, now, 300));
    assertFalse(session.eligible(null, 5, copy.copied(), true, false, false, now, 300));
  }

  @Test public void delayedNotificationMayCrossWatermarkButNewLiveCopiesAreSeparate() {
    connect();
    assertTrue(session.eligible(copy, 5, copy.copied(), false, false, false, START + 300, 300));
    var newer = new ReconnectCopy.Local(6, START + 260, START + 280, 280);
    assertFalse(session.eligible(newer, 6, newer.copied(), false, false, false, START + 300, 300));
    assertFalse(session.eligible(newer, 5, copy.copied(), true, false, false, START + 300, 300));
  }

  @Test public void unknownPeerOrClockJumpKeepsOriginalHistoryFlag() {
    connect();
    assertFalse(session.eligible(copy, 5, copy.copied(), true, false, false, START + 1000, 300));
    session.connected(false, copy, START + 700, START + 710, 710);
    assertFalse(allowed(700));
    session.connected(true, copy, START + 900, START + 910, 910);
    assertFalse(allowed(900));
  }
}
