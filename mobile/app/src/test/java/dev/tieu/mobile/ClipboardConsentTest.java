package dev.tieu.mobile;

import static org.junit.Assert.*;
import java.io.File;
import org.junit.Rule;
import org.junit.Test;
import org.junit.rules.TemporaryFolder;

public class ClipboardConsentTest {
  @Rule public final TemporaryFolder directory = new TemporaryFolder();
  private static final ClipboardConsent.Options BOTH = new ClipboardConsent.Options(true, true);
  private static final ClipboardConsent.Options READ = new ClipboardConsent.Options(true, false);
  private static final ClipboardConsent.Options OFF = new ClipboardConsent.Options(false, false);
  private int capture, receive;

  private ClipboardConsent restart() { return new ClipboardConsent(directory.getRoot()); }

  private void commit(int read, int write) {
    capture = read;
    receive = write;
  }

  private ClipboardConsent.Options load() {
    return restart().restore(capture, receive, this::commit);
  }

  private void failSave(ClipboardConsent.Options desired) {
    assertThrows(IllegalStateException.class, () -> restart().save(desired, (r, w) -> {
      throw new IllegalStateException("simulated SQLite failure");
    }));
  }

  @Test public void failedWriteRevocationSurvivesRepeatedRestartAndExplicitRegrant() {
    commit(1, 1);
    assertEquals(BOTH, load());
    failSave(READ);
    assertEquals(READ, load());
    assertEquals(READ, load());
    restart().save(BOTH, this::commit);
    assertEquals(BOTH, load());
  }

  @Test public void failedReadRevocationCannotRestoreEitherGrant() {
    restart().save(BOTH, this::commit);
    failSave(OFF);
    assertEquals(OFF, load());
    failSave(BOTH);
    assertEquals(OFF, load());
    restart().save(READ, this::commit);
    assertEquals(READ, load());
  }

  @Test public void legacyReadOnlyStaysReadOnlyAndMissingMarkerRevokes() {
    commit(1, 0);
    assertEquals(READ, load());
    assertEquals(READ, load());
    for (File marker : directory.getRoot().listFiles()) assertTrue(marker.delete());
    assertEquals(OFF, load());
  }

  @Test public void priorGrantAloneCannotEnableNewPairing() {
    restart().save(BOTH, this::commit);
    commit(0, 0);
    assertEquals(OFF, load());
    failSave(READ);
    assertEquals(OFF, load());
    restart().save(READ, this::commit);
    assertEquals(READ, load());
  }

  @Test public void markerRemovalFailureStillRevokesDatabase() throws Exception {
    restart().save(BOTH, this::commit);
    File marker = new File(directory.getRoot(), "clipboard-write");
    assertTrue(marker.delete());
    assertTrue(marker.mkdir());
    assertTrue(new File(marker, "block").createNewFile());
    assertThrows(IllegalStateException.class, () -> restart().save(READ, this::commit));
    assertEquals(0, receive);
    assertEquals(OFF, load());
  }
}
