package dev.tieu.mobile;

/** Latest desktop delivery in the running session. Never persisted or sent to the peer. */
enum Receipt {
  NONE(""),
  HISTORY("仅存历史，补传或超出实时范围"),
  DISABLED("仅存历史，自动更新已关闭"),
  DISCONNECTED("仅存历史，连接已中断"),
  EXPIRED("仅存历史，已超出更新时间"),
  LOCKED("写入时已锁屏，未更新"),
  HELD("已收到，等待解锁"),
  RECOVERING("已收到，正在恢复读取"),
  NEWER("手机剪贴板有新变化，已保留"),
  PROTECTED("手机内容受保护或格式不支持"),
  UNAVAILABLE("后台读取服务不可用"),
  UNCONFIRMED("未能确认手机剪贴板写入"),
  WRITTEN("已更新手机剪贴板");

  final String label;
  Receipt(String label) { this.label = label; }

  static Receipt history(boolean enabled, Receipt reason) {
    return enabled ? reason : DISABLED;
  }

  // Called only for an authenticated, current permit. More precise reasons
  // remain local and collapse to the same counters used by older releases.
  WeekStats.Counter counter(boolean onUnlock) {
    return switch (this) {
      case WRITTEN -> onUnlock ? WeekStats.Counter.UNLOCK_WRITTEN : WeekStats.Counter.WRITTEN;
      case UNCONFIRMED -> WeekStats.Counter.UNCONFIRMED;
      default -> WeekStats.Counter.SKIPPED;
    };
  }

  static Receipt skipped(int reason) {
    return switch (reason) {
      case IClipEvents.EXPIRED -> EXPIRED;
      case IClipEvents.PROTECTED_CLIP -> PROTECTED;
      case IClipEvents.NEWER_CLIP -> NEWER;
      case IClipEvents.LOCKED -> LOCKED;
      default -> UNAVAILABLE;
    };
  }
}
