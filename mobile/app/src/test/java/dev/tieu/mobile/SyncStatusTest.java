package dev.tieu.mobile;

import static org.junit.Assert.*;
import org.junit.Test;

public class SyncStatusTest {
  @Test public void initialFailureIsVisibleButIdenticalRetriesAreQuiet() {
    assertFalse(Sync.redundant(false, "正在配对", false, "等待电脑连接", false));
    assertFalse(Sync.redundant(false, "正在连接电脑", false, "等待电脑连接", false));
    assertTrue(Sync.redundant(false, "等待电脑连接", false, "等待电脑连接", false));
    assertFalse(Sync.redundant(true, "已连接", false, "等待电脑连接", false));
    assertTrue(Sync.redundant(true, "已连接", true, "", false));
    assertFalse(Sync.redundant(true, "已连接", true, "", true));
  }
}
