package dev.tieu.mobile;

import static org.junit.Assert.*;
import dev.tieu.mobile.TrialStats.Counts;
import dev.tieu.mobile.TrialStats.End;
import dev.tieu.mobile.TrialStats.Snapshot;
import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.util.Arrays;
import org.junit.Test;

public class TrialStatsTest {
  private static final Counts ZERO = new Counts(0, 0, 0, 0);
  private final TrialStats stats = new TrialStats();

  @Test public void initialConnectionIsNotRecoveryAndIdleUpdatesNeedNoWrites() {
    assertFalse(stats.update(false, false, false, 10));
    assertTrue(stats.update(true, false, false, 100));
    assertFalse(stats.update(true, false, false, 200));
    stats.update(true, true, true, 300);
    assertFalse(stats.update(true, true, true, 400));
    assertEquals(new Snapshot(300, ZERO, ZERO, 0, 0, true), stats.snapshot(400));
  }

  @Test public void overlappingLossesHaveIndependentDurationsAndMaxima() {
    stats.update(true, true, true, 0);
    assertTrue(stats.update(true, false, false, 100));
    assertFalse(stats.update(true, false, false, 110));
    stats.update(true, true, false, 130);
    stats.update(true, false, false, 140);
    stats.update(true, true, true, 150);
    Snapshot sample = stats.snapshot(150);
    assertEquals(new Counts(2, 2, 40, 30), sample.network());
    assertEquals(new Counts(1, 1, 50, 50), sample.reader());
  }

  @Test public void pauseEndsPendingOutagesAndExcludesPausedTime() {
    stats.update(true, true, true, 100);
    stats.update(true, false, false, 200);
    assertTrue(stats.update(false, false, false, 300));
    assertFalse(stats.stop(End.INTERRUPTED, 350));
    stats.update(true, true, true, 10000);
    Counts lost = new Counts(1, 0, 0, 0);
    assertEquals(new Snapshot(250, lost, lost, 0, 0, true), stats.snapshot(10050));
  }

  @Test public void manualDisableAndRetryDoNotInflateReaderStatistics() {
    stats.update(true, true, true, 0);
    stats.manualReaderChange();
    stats.update(true, true, false, 10);
    stats.update(true, true, true, 20);
    stats.update(true, false, false, 30);
    stats.manualReaderChange();
    stats.update(true, true, true, 50);
    assertEquals(new Counts(1, 0, 0, 0), stats.snapshot(50).reader());
    assertEquals(new Counts(1, 1, 20, 20), stats.snapshot(50).network());
  }

  @Test public void elapsedTimeIncludesSleepWithoutIntermediateTicks() {
    long start = 3_000_000_000L, night = 8 * 60 * 60 * 1000L;
    stats.update(true, true, true, start);
    stats.update(true, true, false, start + 10);
    stats.update(true, true, true, start + 10 + night);
    Snapshot sample = stats.snapshot(start + 20 + night);
    assertEquals(new Counts(1, 1, night, night), sample.reader());
    assertEquals(night + 20, sample.runtimeMs());
  }

  @Test public void timeoutAndUnexpectedStopCountOncePerSession() {
    stats.update(true, true, true, 0);
    assertTrue(stats.stop(End.TIMEOUT, 10));
    assertFalse(stats.stop(End.INTERRUPTED, 12));
    stats.update(true, true, true, 40);
    assertTrue(stats.stop(End.INTERRUPTED, 60));
    assertFalse(stats.stop(End.TIMEOUT, 80));
    assertEquals(new Snapshot(30, ZERO, ZERO, 1, 1, false), stats.snapshot(90));
  }

  @Test public void restartConsumesActiveMarkerWithoutCarryingTimersAcrossBoots() throws IOException {
    stats.update(true, true, true, 60000);
    stats.update(true, true, false, 60200);
    TrialStats restarted = new TrialStats(decode(encode(stats.snapshot(60300))));
    Snapshot checkpoint = restarted.snapshot(5);
    assertEquals(new Snapshot(300, ZERO, new Counts(1, 0, 0, 0), 0, 1, false), checkpoint);
    TrialStats next = new TrialStats(decode(encode(checkpoint)));
    next.update(true, true, true, 10);
    assertEquals(1, next.snapshot(15).interrupted());
    assertEquals(0, next.snapshot(15).reader().recoveries());
    assertEquals(305, next.snapshot(15).runtimeMs());
  }

  @Test public void binarySnapshotIsFixedSizeAndRejectsCorruptValues() throws IOException {
    Snapshot sample = new Snapshot(200, new Counts(3, 2, 60, 40), new Counts(1, 1, 5, 5), 1, 2, true);
    byte[] bytes = encode(sample);
    assertEquals(encode(stats.snapshot(0)).length, bytes.length);
    assertEquals(sample, decode(bytes));
    assertThrows(IOException.class, () -> decode(Arrays.copyOf(bytes, bytes.length - 1)));
    bytes[bytes.length - 1] = 2;
    assertThrows(IOException.class, () -> decode(bytes));
    bytes[bytes.length - 1] = 1;
    bytes[0] ^= 1;
    assertThrows(IOException.class, () -> decode(bytes));
    for (Counts bad : new Counts[] {new Counts(0, 1, 2, 2), new Counts(2, 1, 1, 2),
        new Counts(1, 0, 1, 0), new Counts(1, 1, 20, 20)}) {
      Snapshot invalid = new Snapshot(10, ZERO, bad, 0, 0, false);
      assertThrows(IOException.class, () -> decode(encode(invalid)));
    }
  }

  @Test public void largeEventCountsKeepConstantSpaceAndIdleUpdatesAreQuiet() throws IOException {
    long now = 0;
    stats.update(true, true, true, now);
    int initialBytes = encode(stats.snapshot(now)).length;
    for (int i = 0; i < 10000; i++) {
      for (int tick = 0; tick < 10; tick++) {
        now += 3500;
        assertFalse(stats.update(true, true, true, now));
      }
      assertTrue(stats.update(true, false, false, now));
      assertTrue(stats.update(true, false, true, now += 1000));
      assertTrue(stats.update(true, true, true, now += 2000));
    }
    Snapshot result = stats.snapshot(now);
    assertEquals(new Counts(10000, 10000, 10000000, 1000), result.reader());
    assertEquals(new Counts(10000, 10000, 30000000, 3000), result.network());
    assertEquals(93, initialBytes);
    assertEquals(initialBytes, encode(result).length);
    assertEquals(result, decode(encode(result)));
  }

  private static byte[] encode(Snapshot sample) throws IOException {
    var buffer = new ByteArrayOutputStream();
    sample.write(new DataOutputStream(buffer));
    return buffer.toByteArray();
  }

  private static Snapshot decode(byte[] bytes) throws IOException {
    return Snapshot.read(new DataInputStream(new ByteArrayInputStream(bytes)));
  }
}
