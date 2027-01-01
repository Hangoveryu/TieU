package dev.tieu.mobile;

import android.app.Activity;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.Looper;
import android.view.WindowManager;
import java.io.FileDescriptor;
import java.io.PrintWriter;
import java.security.SecureRandom;
import java.util.ArrayList;
import java.util.Base64;
import java.util.Collections;
import java.util.List;

/** Device SQLite tests, in their own APK and UID. No network or clipboard calls. */
public final class StoreMatrix extends Activity {
  private final ReconnectCopy session = new ReconnectCopy();
  private volatile String state = "RUNNING";
  private int cases, sent, received, pages;
  private WeekRecorder week;
  private final long epoch = System.currentTimeMillis() - 60000;

  @Override protected void onCreate(Bundle saved) {
    super.onCreate(saved);
    if (!"ranchu".equals(Build.HARDWARE) || !"dev.tieu.avdstore".equals(getPackageName())) {
      finish();
      return;
    }
    getWindow().addFlags(WindowManager.LayoutParams.FLAG_KEEP_SCREEN_ON);
    week = new WeekRecorder(this, Runnable::run, new Handler(Looper.getMainLooper()), () -> {});
    new Thread(() -> {
      try (SyncStore store = new SyncStore(this, week)) {
        check(!store.info().configured() && store.history("").isEmpty());
        for (int size : new int[]{0, 1, 8, 9, 500}) {
          for (int mode = 0; mode < 4; mode++) {
            matrix(store, size, (mode & 1) != 0, (mode & 2) != 0);
            cases++;
          }
        }
        limits(store);
        unlockReference(store);
        restart(store);
        state = "PASS " + cases + " " + sent + " " + received + " " + pages;
      } catch (Exception | AssertionError error) {
        // Only a source line and case number leave this disposable test.
        int line = 0;
        for (StackTraceElement frame : error.getStackTrace())
          if (frame.getClassName().equals(StoreMatrix.class.getName()) &&
              !frame.getMethodName().equals("check")) { line = frame.getLineNumber(); break; }
        state = "FAIL " + cases + " " + line;
      }
    }, "store-matrix").start();
  }

  @Override public void dump(String prefix, FileDescriptor fd, PrintWriter out, String[] args) {
    out.println("TIEU_STORE " + state);
  }

  private static void check(boolean ok) {
    if (!ok) throw new AssertionError();
  }

  private void pair(SyncStore store, boolean upload) throws Exception {
    // Synthetic, never opened on the network. Exercise AndroidKeyStore under
    // the lab package's own UID, with the actual save / confirm / forget path.
    byte[] bytes = new byte[32];
    SecureRandom random = new SecureRandom();
    Base64.Encoder encoder = Base64.getUrlEncoder().withoutPadding();
    random.nextBytes(bytes);
    String pin = encoder.encodeToString(bytes);
    random.nextBytes(bytes);
    Peer peer = Peer.parse("tieu://pair/1/10.0.2.2/39768/" + pin + "/" + encoder.encodeToString(bytes));
    store.begin(peer, upload);
    check(!store.info().paired() && store.peer().invitation != null);
    store.confirm(peer.confirmed());
    check(store.info().paired() && store.peer().invitation == null);
  }

  private SyncStore.Request page(SyncStore store) {
    return store.prepare(Long.MAX_VALUE, session, 0);
  }

  private void matrix(SyncStore store, int size, boolean upload, boolean download) throws Exception {
    if (size > 0) store.local("本机-0", epoch - 20, null);
    for (int i = 0; i < size; i++) store.local("本机-" + i, epoch + i / 3, null);
    check(store.history("").size() == size && store.info().pending() == 0);
    pair(store, upload);
    int out = upload ? size : 0, in = download ? size : 0;
    check(store.info().pending() == out);
    for (int base = 0; base < Math.max(in, out); base += 8) {
      SyncStore.Request req = page(store);
      SyncStore.Request retry = page(store);
      check(req.cursor() == Math.min(in, base) && req.cursor() == retry.cursor());
      List<Wire.Item> data = req.outgoing();
      check(data.size() == Math.max(0, Math.min(8, out - base)) && retry.outgoing().size() == data.size());
      for (int j = 0; j < data.size(); j++) {
        Wire.Item item = data.get(j);
        check(item.sequence == base + j + 1 && item.createdAt == epoch + (base + j) / 3);
        check(item.historical && !item.code && !item.reconnect && item.startup == null);
        check(item.text.equals("本机-" + (base + j)) && retry.outgoing().get(j).text.equals(item.text));
        sent++;
      }
      List<Wire.Item> items = new ArrayList<>();
      for (int j = base; j < Math.min(in, base + 8); j++) {
        items.add(new Wire.Item(j + 1, epoch + 1000 + j, "电脑-" + j, true));
        received++;
      }
      Wire.Batch batch = new Wire.Batch(Math.min(base + 8, out), items);
      check(store.merge(req, batch) == null && store.merge(page(store), batch) == null);
      check(store.info().pending() == Math.max(0, out - base - 8));
      pages++;
    }
    check(page(store).cursor() == in && page(store).outgoing().isEmpty());
    List<Sync.Row> rows = store.history("");
    check(rows.size() == Math.min(500, size + in));
    for (int i = 0; i < rows.size(); i++) {
      Sync.Row row = rows.get(i);
      boolean fromPc = i < in;
      int key = fromPc ? in - i - 1 : size - (i - in) - 1;
      check(row.remote == fromPc && row.text.equals((fromPc ? "电脑-" : "本机-") + key));
      check(row.createdAt == epoch + (fromPc ? 1000 + key : key / 3));
    }
    store.clear();
    check(page(store).cursor() == in && store.history("").isEmpty());
    store.forget();
    check(!store.info().configured() && page(store).cursor() == 0);
  }

  private void limits(SyncStore store) throws Exception {
    pair(store, false);
    for (int i = 0; i < 520; i++) store.local("离线-" + i, epoch + i, null);
    check(store.info().pending() == 500 && store.history("").size() == 500);
    check(page(store).outgoing().get(0).text.equals("离线-20"));
    // Even a remote item with a later clock cannot evict an unsent local copy.
    Wire.Item ahead = new Wire.Item(1, epoch + 5000, "较新远端", true);
    store.merge(page(store), new Wire.Batch(0, Collections.singletonList(ahead)));
    check(store.info().pending() == 500 && store.history("较新远端").isEmpty());
    store.clear();
    String exact = new String(new char[5461]).replace((char) 0, '界') + "a";
    store.local(exact, epoch, null);
    store.local(exact + "b", epoch + 1, null);
    store.local("000000", epoch + 2, null);
    store.local("password=sample", epoch + 3, null);
    check(store.history("").size() == 1 && page(store).outgoing().get(0).text.equals(exact));
    store.shareCodes(true);
    store.local("000000", epoch + 4, null);
    check(store.info().pending() == 2);
    store.shareCodes(false);
    store.includeHistory();
    check(store.info().pending() == 1 && page(store).outgoing().get(0).text.equals(exact));
    store.forget();
    store.clear();
  }

  private void unlockReference(SyncStore store) throws Exception {
    pair(store, false);
    long time = System.currentTimeMillis();
    String sample = "跨端-示例";
    Wire.Item first = new Wire.Item(1, time, sample, false);
    store.merge(page(store), new Wire.Batch(0, Collections.singletonList(first)));
    long id = store.remoteId(sample, time);
    check(id > 0 && sample.equals(store.remoteText(id, time)));
    check(store.remoteId(sample, time + 1) == 0 && store.remoteText(id, time + 1) == null);
    check(store.remoteId(sample + " ", time) == 0);

    // A later identical body, deletion and a local copy with the same
    // timestamp must not make an old held reference valid again.
    Wire.Item newer = new Wire.Item(2, time + 1, sample, false);
    store.merge(page(store), new Wire.Batch(0, Collections.singletonList(newer)));
    long next = store.remoteId(sample, time + 1);
    check(next > id && store.remoteText(id, time) == null && store.remoteId(sample, time) == 0);
    store.delete(next);
    check(store.remoteText(next, time + 1) == null && store.remoteId(sample, time + 1) == 0);
    store.local(sample, time + 1, null);
    check(store.remoteId(sample, time + 1) == 0 && store.remoteText(next, time + 1) == null);
    store.clear();
    store.forget();
  }

  private void restart(SyncStore store) throws Exception {
    check(store.local("未配对", epoch - 3, new StartupCopy(() -> true)) == 0);
    store.clear();
    pair(store, false);
    check(store.local("手动发送", epoch - 2, null) == 0);
    check(store.local("000000", epoch - 1, new StartupCopy(() -> true)) == 0);
    store.clear();
    check(store.local("保留的末条", epoch, new StartupCopy(() -> true)) == 2);
    store.close();
    try (SyncStore reopened = new SyncStore(this, week)) {
      check(reopened.info().paired() && reopened.peer().invitation == null);
      check(page(reopened).outgoing().size() == 1 && page(reopened).outgoing().get(0).historical);
      Wire.Item bad = new Wire.Item(1, epoch, "password=sample", true);
      reopened.merge(page(reopened), new Wire.Batch(2, Collections.singletonList(bad)));
      check(page(reopened).cursor() == 1 && reopened.history("").size() == 1);
      check(reopened.info().pending() == 0 && page(reopened).outgoing().isEmpty());
      reopened.forget();
    }
  }
}
