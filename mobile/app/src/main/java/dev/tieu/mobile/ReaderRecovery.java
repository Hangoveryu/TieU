package dev.tieu.mobile;

/** Pure policy. All times are elapsed milliseconds, including time asleep. */
final class ReaderRecovery {
  enum Phase {
    OFF("手动发送"), STARTING("正在启动读取"), ACTIVE("自动读取中"),
    RETRY("正在恢复读取"), MANAGER("需启动 Shizuku"), DENIED("需重新授权"),
    UNSUPPORTED("服务不兼容"), EXHAUSTED("读取已中断");

    final String label;
    Phase(String label) { this.label = label; }

    boolean blocked() {
      return this == MANAGER || this == DENIED || this == UNSUPPORTED || this == EXHAUSTED;
    }
  }

  private static final int[] DELAYS = {1000, 3000, 10000, 30000};
  private static final int STABLE = 60000;
  private Phase phase = Phase.OFF;
  private int retries;
  private long due, activeSince;

  Phase phase() { return phase; }

  void reset() {
    phase = Phase.OFF;
    retries = 0;
    due = 0;
  }

  boolean begin(long now, boolean unlocked) {
    if (phase != Phase.OFF && phase != Phase.RETRY) return false;
    if (!unlocked || now < due) {
      phase = Phase.RETRY;
      return false;
    }
    phase = Phase.STARTING;
    return true;
  }

  void ready(long now) {
    if (phase != Phase.STARTING) return;
    activeSince = now;
    phase = Phase.ACTIVE;
  }

  void fail(ClipboardAccess.Failure failure, long now) {
    if (phase != Phase.STARTING && phase != Phase.ACTIVE) return;
    // A reader that starts and immediately dies must still consume its budget.
    if (phase == Phase.ACTIVE && now - activeSince >= STABLE) retries = 0;
    switch (failure) {
      case MANAGER -> phase = Phase.MANAGER;
      case DENIED -> phase = Phase.DENIED;
      case UNSUPPORTED -> phase = Phase.UNSUPPORTED;
      case TRANSIENT -> schedule(now);
    }
  }

  void managerReturned(long now) {
    if (phase == Phase.MANAGER) schedule(now);
  }

  private void schedule(long now) {
    if (retries >= DELAYS.length) {
      phase = Phase.EXHAUSTED;
      return;
    }
    phase = Phase.RETRY;
    due = now + DELAYS[retries++];
  }

  long delay(long now) { return phase == Phase.RETRY ? Math.max(0, due - now) : -1; }

  static String detail(Phase phase, boolean paired, boolean running, int pending) {
    String mode = paired && running ? phase.label : "";
    if (pending > 0) return (mode.isEmpty() ? "" : mode + " · ") + pending + " 条待发送";
    return mode.isEmpty() ? "轻点记录复制，长按查看全文" : mode;
  }
}
