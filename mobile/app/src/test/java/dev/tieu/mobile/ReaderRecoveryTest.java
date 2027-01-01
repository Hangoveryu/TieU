package dev.tieu.mobile;

import static dev.tieu.mobile.ClipboardAccess.Failure.TRANSIENT;
import static dev.tieu.mobile.ReaderRecovery.Phase.*;
import static org.junit.Assert.*;
import org.junit.Test;

public class ReaderRecoveryTest {
  private final ReaderRecovery reader = new ReaderRecovery();

  @Test public void rapidDeathsDoNotResetTheBudget() {
    long now = 0;
    for (int delay : new int[] {1000, 3000, 10000, 30000}) {
      assertTrue(reader.begin(now, true));
      assertFalse(reader.begin(now, true));
      reader.ready(now);
      reader.fail(TRANSIENT, now += 59999);
      assertEquals(RETRY, reader.phase());
      assertEquals(delay, reader.delay(now));
      assertFalse(reader.begin(now + delay - 1, true));
      now += delay;
    }
    assertTrue(reader.begin(now, true));
    reader.fail(TRANSIENT, now);
    assertEquals(EXHAUSTED, reader.phase());
    reader.managerReturned(now);
    assertFalse(reader.begin(Long.MAX_VALUE, true));
    reader.reset();
    assertTrue(reader.begin(now, true));
  }

  @Test public void sustainedSuccessRestoresTheBudget() {
    assertTrue(reader.begin(0, true));
    reader.fail(TRANSIENT, 20);
    assertTrue(reader.begin(1020, true));
    reader.ready(1030);
    reader.fail(TRANSIENT, 61030);
    assertEquals(1000, reader.delay(61030));
  }

  @Test public void lockedWaitsForUnlockAndPauseIgnoresLateEvents() {
    assertFalse(reader.begin(50, false));
    assertTrue(reader.begin(51, true));
    reader.fail(TRANSIENT, 80);
    assertFalse(reader.begin(1080, false));
    assertEquals(0, reader.delay(2000));
    assertTrue(reader.begin(2001, true));
    reader.reset();
    reader.ready(2020);
    reader.fail(TRANSIENT, 2021);
    reader.managerReturned(2022);
    assertEquals(OFF, reader.phase());
    assertEquals(-1, reader.delay(9999));
  }

  @Test public void noRetryOnMissingGrantOrUnsupportedManager() {
    for (ClipboardAccess.Failure issue : new ClipboardAccess.Failure[] {ClipboardAccess.Failure.DENIED, ClipboardAccess.Failure.UNSUPPORTED}) {
      reader.reset();
      assertTrue(reader.begin(0, true));
      reader.fail(issue, 10);
      reader.managerReturned(20);
      assertTrue(reader.phase().blocked());
      assertEquals(-1, reader.delay(20));
      assertFalse(reader.begin(1000000, true));
    }
  }

  @Test public void managerReturnWakesOnlyManagerFailureOnce() {
    assertTrue(reader.begin(0, true));
    reader.fail(ClipboardAccess.Failure.MANAGER, 100);
    assertFalse(reader.begin(10000, true));
    reader.managerReturned(10001);
    reader.managerReturned(10002);
    assertEquals(999, reader.delay(10002));
    assertTrue(reader.begin(11001, true));
  }

  @Test public void statusDistinguishesConnectionFromReadingAndQueue() {
    assertEquals("自动读取中", ReaderRecovery.detail(ACTIVE, true, true, 0));
    assertEquals("需启动 Shizuku · 2 条待发送",
        ReaderRecovery.detail(ReaderRecovery.Phase.MANAGER, true, true, 2));
    assertEquals("2 条待发送", ReaderRecovery.detail(OFF, true, false, 2));
    assertEquals("手动发送", ReaderRecovery.detail(OFF, true, true, 0));
  }

  @Test public void onlyIncomingOrAcknowledgedDataCountsAsTransfer() {
    assertEquals(SyncLink.Transfer.NONE, SyncLink.transfer(false, 0, 9));
    assertEquals(SyncLink.Transfer.NONE, SyncLink.transfer(false, 8, 7));
    assertEquals(SyncLink.Transfer.SENT, SyncLink.transfer(false, 8, 8));
    assertEquals(SyncLink.Transfer.RECEIVED, SyncLink.transfer(true, 8, 8));
  }
}
