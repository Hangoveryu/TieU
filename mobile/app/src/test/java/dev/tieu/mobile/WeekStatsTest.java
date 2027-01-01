package dev.tieu.mobile;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.nio.ByteBuffer;
import java.util.Arrays;
import org.junit.Test;
import static dev.tieu.mobile.WeekStats.*;
import static dev.tieu.mobile.WeekStats.Counter.*;
import static org.junit.Assert.*;

public class WeekStatsTest {
  private static final long START = 1_800_000_021_234L;
  private final WeekStats week = new WeekStats(START, 10);

  private void tick(long ms) { week.advance(START + ms, ms + 10); }

  @Test public void splitAt24HoursAndOnlyAutomaticRecoveries() {
    week.update(true, true, true);
    tick(DAY - 4000);
    week.update(true, false, false);
    tick(DAY + 2000);
    week.update(true, true, true);
    week.count(CAPTURED, 3);
    tick(DAY + 5000);
    week.manualReaderChange();
    week.update(true, true, false);
    week.update(true, true, true);
    week.stop(true);
    week.stop(true);
    tick(DAY * 3L);
    int[] result = week.report();
    assertEquals(114, result.length);
    assertEquals(START / MINUTE, result[0]);
    assertEquals(4320, result[1]);
    assertArrayEquals(new int[]{86400, 86396, 86396, 1, 0, 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0},
        Arrays.copyOfRange(result, 2, 18));
    assertArrayEquals(new int[]{5, 3, 3, 0, 1, 0, 1, 3, 0, 0, 0, 0, 0, 1, 0, 0},
        Arrays.copyOfRange(result, 18, 34));
    assertArrayEquals(new int[80], Arrays.copyOfRange(result, 34, 114));
  }

  @Test public void exactCutoffAndDeliveryGraceCannotReopen() throws IOException {
    week.update(true, true, true);
    tick(WINDOW - 1);
    week.count(HELD, 1);
    assertFalse(week.complete());
    tick(WINDOW);
    week.count(WRITTEN, 1);
    assertTrue(week.complete());
    assertFalse(week.stop(false));
    assertEquals(10080, week.report()[1]);
    assertEquals(604800, total(week.report(), RUNNING));
    assertEquals(1, total(week.report(), HELD));
    assertEquals(0, total(week.report(), WRITTEN));
    WeekStats restored = restore(bytes(), WINDOW);
    assertArrayEquals(week.report(), restored.report());
    assertFalse(restored.update(true, true, true));
    tick(WINDOW + 2L * DAY - 1);
    assertTrue(week.sendable());
    tick(WINDOW + 2L * DAY);
    assertFalse(week.sendable());
    week.advance(START + 1000, WINDOW + 2L * DAY + 20);
    assertFalse(week.sendable());
  }

  @Test public void abruptProcessLossCannotExtendWindowOrInventUptime() throws IOException {
    week.update(true, true, true);
    tick(120_000);
    week.count(RECEIVED, 3);
    WeekStats restart = restore(bytes(), DAY);
    assertEquals(1, total(restart.report(), INTERRUPTED));
    assertEquals(120, total(restart.report(), RUNNING));
    assertEquals(3, total(restart.report(), RECEIVED));
    assertEquals(0, total(restart.report(), RECONNECT));
    var buffer = new ByteArrayOutputStream();
    restart.write(new DataOutputStream(buffer));
    WeekStats second = restore(buffer.toByteArray(), 2L * DAY);
    assertEquals(1, total(second.report(), INTERRUPTED));
    second.update(true, true, true);
    second.advance(START + WINDOW, 5L * DAY);
    assertTrue(second.complete());
    assertEquals(120 + 5 * 86400L, total(second.report(), RUNNING));
  }

  @Test public void rejectMalformedStateAndBackwardsWallAfterRestart() throws IOException {
    week.update(true, true, true);
    tick(2 * MINUTE);
    byte[] valid = bytes();
    assertEquals(465, valid.length);
    assertThrows(IOException.class, () -> restore(valid, MINUTE));
    assertThrows(IOException.class, () -> restore(Arrays.copyOf(valid, 464), DAY));
    assertThrows(IOException.class, () -> restore(Arrays.copyOf(valid, 466), DAY));
    for (int[] patch : new int[][]{{0, 0}, {12, -1}, {12, 10081}, {17, DAY + 1},
        {21, 3 * MINUTE}, {25, -1}, {29, Integer.MAX_VALUE}, {17 + 64, 1}}) {
      byte[] damaged = valid.clone();
      ByteBuffer.wrap(damaged).putInt(patch[0], patch[1]);
      assertThrows(IOException.class, () -> restore(damaged, DAY));
    }
    valid[16] = 2;
    assertThrows(IOException.class, () -> restore(valid, DAY));
  }

  @Test public void reportsAreImmutableSnapshotsBoundedAndReused() {
    week.update(true, true, true);
    int[] initial = week.report();
    tick(55000);
    assertSame(initial, week.report());
    week.count(WRITTEN, 1);
    week.count(UNLOCK_WRITTEN, 2);
    week.count(SKIPPED, 3);
    week.count(UNCONFIRMED, 4);
    week.count(RECEIVED, Integer.MAX_VALUE);
    week.count(RECEIVED, -5);
    int[] report = week.report();
    assertNotSame(initial, report);
    assertEquals(0, initial[2 + WRITTEN.ordinal()]);
    assertArrayEquals(new int[]{1, 2, 3, 4}, Arrays.copyOfRange(report, 11, 15));
    assertEquals(1_000_000_000, total(report, RECEIVED));
    assertSame(report, week.report());
    tick(60000);
    assertNotSame(report, week.report());
  }

  @Test public void timeJumpsDoNotInflateOrExtendWindow() {
    week.update(true, false, true);
    week.advance(START + DAY, 1010);
    assertEquals(1, total(week.report(), RUNNING));
    week.advance(START + MINUTE, 6L * DAY + 1010);
    assertTrue(week.complete());
    assertEquals(1 + 6 * 86400L, total(week.report(), READING));
  }

  @Test public void slightClockCorrectionAfterRestartCannotOverflowADay() throws IOException {
    week.update(true, true, true);
    tick(DAY - 1000);
    week.stop(true);
    WeekStats next = restore(bytes(), DAY - 2000);
    next.update(true, true, true);
    next.advance(START + DAY, 2000);
    assertEquals(86400, total(next.report(), RUNNING));
    assertEquals(86400, total(next.report(), CONNECTED));
    assertEquals(86400, total(next.report(), READING));
  }

  private byte[] bytes() throws IOException {
    var output = new ByteArrayOutputStream();
    week.write(new DataOutputStream(output));
    return output.toByteArray();
  }

  private static WeekStats restore(byte[] data, long offset) throws IOException {
    return WeekStats.restore(new DataInputStream(new ByteArrayInputStream(data)), START + offset, 0);
  }
}
