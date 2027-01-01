package dev.tieu.mobile;

import static org.junit.Assert.*;
import org.junit.Test;

public class ReceiptTest {
  @Test public void historyExplainsPhonePriorityOnlyWhenAutomaticUpdatesAreOn() {
    for (Receipt reason : new Receipt[]{Receipt.NEWER, Receipt.HISTORY, Receipt.DISCONNECTED}) {
      assertEquals(Receipt.DISABLED, Receipt.history(false, reason));
      assertEquals(reason, Receipt.history(true, reason));
    }
  }

  @Test public void readerReasonsRemainLocalAndUnknownReasonsNeverConfirmAWrite() {
    assertEquals(Receipt.PROTECTED, Receipt.skipped(IClipEvents.PROTECTED_CLIP));
    assertEquals(Receipt.NEWER, Receipt.skipped(IClipEvents.NEWER_CLIP));
    assertEquals(Receipt.EXPIRED, Receipt.skipped(IClipEvents.EXPIRED));
    assertEquals(Receipt.LOCKED, Receipt.skipped(IClipEvents.LOCKED));
    assertEquals(Receipt.UNAVAILABLE, Receipt.skipped(IClipEvents.UNAVAILABLE));
    assertEquals(Receipt.UNAVAILABLE, Receipt.skipped(Integer.MAX_VALUE));
    for (Receipt skipped : new Receipt[]{Receipt.PROTECTED, Receipt.NEWER, Receipt.EXPIRED,
        Receipt.LOCKED, Receipt.UNAVAILABLE, Receipt.DISCONNECTED}) {
      assertEquals(WeekStats.Counter.SKIPPED, skipped.counter(false));
      assertEquals(WeekStats.Counter.SKIPPED, skipped.counter(true));
    }
  }

  @Test public void onlyConfirmedWritesCountAsSuccessful() {
    assertEquals(WeekStats.Counter.WRITTEN, Receipt.WRITTEN.counter(false));
    assertEquals(WeekStats.Counter.UNLOCK_WRITTEN, Receipt.WRITTEN.counter(true));
    assertEquals(WeekStats.Counter.UNCONFIRMED, Receipt.UNCONFIRMED.counter(false));
    assertEquals(WeekStats.Counter.UNCONFIRMED, Receipt.UNCONFIRMED.counter(true));
  }
}
