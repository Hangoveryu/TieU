package dev.tieu.mobile;

import static org.junit.Assert.*;
import org.junit.Test;

public class WakeRetryTest {
  private final WakeRetry wake = new WakeRetry();

  @Test public void failedDialConsumesTheTemporaryRetryBudget() {
    assertEquals(5000, wake.connectTimeout(4000, true));
    assertEquals(30000, wake.afterFailure(4000, 9000, 30000));
    wake.outgoing(10000, 1);
    assertEquals(5000, wake.connectTimeout(10001, false));
    assertEquals(2000, wake.connectTimeout(10001, true));
    // The previous policy could spend 5s dialing and then sleep another 3s.
    assertEquals(1000, wake.afterFailure(10001, 12001, 30000));
    assertEquals(2850, wake.afterFailure(14000, 14150, 30000));
    assertEquals(1000, wake.afterFailure(14000, 14150, 1000));
    assertEquals(500, wake.afterFailure(18000, 23000, 30000));
    assertEquals(5000, wake.connectTimeout(100000, true));
    assertEquals(30000, wake.afterFailure(99000, 100000, 30000));
    wake.outgoing(110000, 2);
    wake.succeeded(2);
    assertEquals(5000, wake.connectTimeout(110001, true));
    assertEquals(30000, wake.afterFailure(110000, 110001, 30000));
  }

  @Test public void offlineCopyOnlyShortensTheExistingWaitTemporarily() {
    assertEquals(30000, wake.backoff(4000, 30000));
    wake.outgoing(4000, 1);
    assertEquals(1000, wake.backoff(4001, 1000));
    assertEquals(3000, wake.backoff(93999, 30000));
    assertEquals(30000, wake.backoff(94000, 30000));
    wake.outgoing(150000, 2);
    wake.succeeded(2);
    assertEquals(30000, wake.backoff(150001, 30000));
  }

  @Test public void lateHeartbeatAndEarlierPagesCannotAcknowledgeANewCopy() {
    wake.outgoing(1000, 9);
    wake.succeeded(0);
    assertEquals(2000, wake.connectTimeout(1001, true));
    wake.outgoing(1010, 10);
    wake.succeeded(8);
    wake.succeeded(9);
    assertEquals(3000, wake.backoff(1020, 30000));
    wake.succeeded(11);
    assertEquals(30000, wake.backoff(1021, 30000));
    wake.outgoing(1030, 0);
    assertEquals(5000, wake.connectTimeout(1031, true));
  }

  @Test public void secondWakeMayPollOnlineWithoutRenewingFastReconnect() {
    assertTrue(wake.screenOn(20000, true));
    assertEquals(0, wake.delay(20010, 3000, false));
    assertTrue(wake.screenOn(21000, true));
    assertFalse(wake.screenOn(21001, false));
    assertEquals(3000, wake.delay(21002, 3000, false));
    assertTrue(wake.screenOn(30100, false));
  }

  @Test public void normalIdleNeverForcesAReconnect() {
    assertFalse(wake.stale(100000, 0, true));
    assertEquals(30000, wake.delay(100000, 30000, false));
    assertEquals(0, wake.delay(101000, 30000, true));
    assertEquals(1000, wake.delay(101100, 1000, true));
    assertEquals(9900, wake.delay(101100, 30000, true));
    assertEquals(0, wake.delay(111000, 30000, true));
  }

  @Test public void lockedPrewarmAndUnlockShareOneFastFailureRetry() {
    assertTrue(wake.request(36000, true));
    assertFalse(wake.request(36001, true));
    // Unlock may still prompt an ordinary exchange during the screen cooldown.
    assertTrue(wake.request(36100, false));
    assertEquals(0, wake.delay(36200, 1000, false));
    assertEquals(2000, wake.delay(36201, 2000, false));
    assertTrue(wake.request(36300, false));
    assertEquals(2000, wake.delay(36300, 2000, false));
    assertEquals(9900, wake.delay(36300, 30000, true));
    assertTrue(wake.request(46200, true));
    assertEquals(0, wake.delay(46200, 30000, false));
  }

  @Test public void staleShortcutOnlyAppliesBetweenIdleExchanges() {
    wake.request(36000, true);
    assertFalse(wake.stale(36000, -1, true));
    assertFalse(wake.stale(36000, 1001, true));
    assertFalse(wake.stale(36000, 1000, false));
    assertTrue(wake.stale(36000, 1000, true));
    assertEquals(0, wake.delay(36001, 1000, false));
    assertFalse(wake.stale(36002, 1000, true));
  }

  @Test public void healthyReplyAndExpiredWakeCannotAccelerateLaterFailures() {
    wake.request(0, false);
    wake.succeeded(0);
    assertEquals(1000, wake.delay(1, 1000, false));
    wake.request(100000, true);
    assertFalse(wake.stale(115000, 0, true));
    assertEquals(30000, wake.delay(115000, 30000, false));
  }

  @Test public void sleepingThroughOneNetworkReadStillAllowsPromptRecovery() {
    wake.request(200, false);
    assertEquals(0, wake.delay(12200, 1000, false));
    assertEquals(30000, wake.delay(12200, 30000, false));
  }
}
