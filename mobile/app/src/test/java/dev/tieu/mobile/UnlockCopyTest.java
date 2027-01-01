package dev.tieu.mobile;

import static org.junit.Assert.*;

import org.junit.Test;

public class UnlockCopyTest {
  private static final long START = 1000000, HELD = 20000, NIGHT = 8 * 3600000L;

  @Test public void waitAcrossNightDoesNotGrantAnOrdinaryStaleCopy() {
    UnlockCopy item = new UnlockCopy(START, START + 1000, HELD);
    long wall = item.received + NIGHT, now = HELD + NIGHT;
    assertTrue(item.valid(wall, now));
    assertFalse(Freshness.canReplace(START, START - 1, wall, now, now + 1500));
    assertTrue(Freshness.canReplace(START, START - 1, wall, now, now + 1500, HELD));
    assertTrue(Freshness.canReplace(START, 0, wall, now, now + 1, HELD));
    assertFalse(Freshness.canReplace(START, START + 1, wall, now, now + 1, HELD));
    assertFalse(Freshness.canReplace(START, wall, wall, now, now + 1, HELD));
  }

  @Test public void staleAtArrivalOrShiftedClockCannotBeReplayed() {
    assertFalse(new UnlockCopy(START, START + 30001, HELD).valid(START + 30001, HELD));
    assertFalse(new UnlockCopy(START, START - 501, HELD).valid(START - 501, HELD));
    UnlockCopy item = new UnlockCopy(START, START, HELD);
    assertFalse(item.valid(START + NIGHT + 501, HELD + NIGHT));
    assertFalse(item.valid(START + NIGHT - 501, HELD + NIGHT));
    assertFalse(item.valid(START, HELD - 1));
    assertFalse(Freshness.canReplace(START, 0, START + NIGHT + 30001,
        HELD + NIGHT, HELD + NIGHT + 1500, HELD));
    assertFalse(Freshness.canReplace(START, 0, START, HELD, HELD + 1500, HELD + 1));
  }

  @Test public void onlyOneReadWhetherUnlockOrDatabaseFinishesFirst() {
    for (boolean unlockFirst : new boolean[]{true, false}) {
      UnlockCopy item = new UnlockCopy(START, START, HELD);
      if (unlockFirst) item.open(HELD + NIGHT);
      else item.row = 7;
      assertFalse(item.beginRead());
      item.row = 7;
      item.open(HELD + NIGHT);
      assertTrue(item.beginRead());
      item.open(HELD + NIGHT + 1000);
      assertFalse(item.beginRead());
    }
  }

  @Test public void unlockRecoveryAndWritePermitHaveIndependentDeadlines() {
    UnlockCopy item = new UnlockCopy(START, START, HELD);
    item.open(HELD + NIGHT);
    item.open(HELD + NIGHT + 14000);
    assertTrue(item.valid(START + NIGHT + 14999, HELD + NIGHT + 14999));
    assertFalse(item.valid(START + NIGHT + 15000, HELD + NIGHT + 15000));
    long wall = START + NIGHT, now = HELD + NIGHT;
    assertFalse(Freshness.canReplace(START, 0, wall, now, now, HELD));
    assertFalse(Freshness.canReplace(START, 0, wall, now, now + 1501, HELD));
    assertFalse(Freshness.canReplace(START, -1, wall, now, now + 1, HELD));
  }

  @Test public void newerCopyDuringReaderRestartInheritsTheOriginalWakeDeadline() {
    long wake = HELD + NIGHT;
    assertFalse(UnlockCopy.recovering(-1, wake));
    assertTrue(UnlockCopy.recovering(wake, wake + 4000));
    UnlockCopy newer = new UnlockCopy(START + NIGHT + 4000, START + NIGHT + 4100, wake + 4100);
    newer.open(wake);
    assertTrue(newer.valid(START + NIGHT + 5000, wake + 5000));
    assertFalse(newer.valid(START + NIGHT + 15000, wake + 15000));
  }
}
