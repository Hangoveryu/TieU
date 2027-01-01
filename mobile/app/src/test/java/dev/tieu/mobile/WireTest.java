package dev.tieu.mobile;

import static org.junit.Assert.*;

import java.io.ByteArrayInputStream;
import java.io.ByteArrayOutputStream;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.nio.charset.StandardCharsets;
import java.util.Arrays;
import java.util.Base64;
import java.util.Collections;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.FutureTask;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.TimeoutException;
import org.junit.Test;

/** Synthetic frames only. No socket, device, keystore or system clock access. */
public final class WireTest {
  private static final long NOW = 1_790_000_000_000L;
  private static final long LAST = 253402300799999L;

  @Test public void weeklyDiagnosticsRequireExactOptInAndFixedWidth() throws Exception {
    for (long cursor : new long[]{0, 17, Long.MAX_VALUE - 2, Long.MAX_VALUE}) {
      var bytes = new ByteArrayOutputStream();
      assertEquals(cursor == Long.MAX_VALUE, Wire.probeWeek(
          new DataInputStream(new ByteArrayInputStream(send(cursor, 0))), new DataOutputStream(bytes)));
      assertArrayEquals(send(Long.MAX_VALUE - 2, 0), bytes.toByteArray());
    }
    var bytes = new ByteArrayOutputStream();
    var out = new DataOutputStream(bytes);
    Wire.writeReport(out, null);
    Wire.writeReport(out, new int[113]);
    assertArrayEquals(new byte[2], bytes.toByteArray());
    bytes.reset();
    var counts = new int[114];
    counts[0] = 123;
    counts[113] = 67;
    Wire.writeReport(out, counts);
    assertEquals(457, bytes.size());
    var input = new DataInputStream(new ByteArrayInputStream(bytes.toByteArray()));
    assertEquals(1, input.readUnsignedByte());
    for (int n : counts) assertEquals(n, input.readInt());
  }

  @Test public void emptyProbeDistinguishesLegacyPeerAndNeverAcknowledgesData() throws Exception {
    for (long cursor : new long[]{0, 17, Long.MAX_VALUE}) {
      ByteArrayOutputStream bytes = new ByteArrayOutputStream();
      boolean supported = Wire.probe(new DataInputStream(new ByteArrayInputStream(send(cursor, 0))),
          new DataOutputStream(bytes));
      assertEquals(cursor == Long.MAX_VALUE, supported);
      assertArrayEquals(send(Long.MAX_VALUE, 0), bytes.toByteArray());
    }
    byte[] nonEmpty = send(Long.MAX_VALUE, 0, new Wire.Item(1, NOW, "sample", true));
    assertThrows(IOException.class, () -> Wire.probe(new DataInputStream(new ByteArrayInputStream(nonEmpty)),
        new DataOutputStream(new ByteArrayOutputStream())));
  }

  @Test public void codesCarryExplicitOutboundFlagAndCannotComeBack() throws Exception {
    String body = "【示例】验证码 012345\n  ";
    for (boolean old : new boolean[]{false, true}) {
      byte[] payload = send(0, 0, new Wire.Item(1, NOW, body, old, true));
      assertEquals(old ? 3 : 2, payload[25]);
      assertEquals(body, new String(payload, 30, payload.length - 30, StandardCharsets.UTF_8));
      assertThrows(IOException.class, () -> read(payload, 0, 0));
    }
  }

  @Test public void secondProbeIsNotAnAcknowledgementAndNeedsExactReply() throws Exception {
    for (long cursor : new long[]{0, 17, Long.MAX_VALUE - 1, Long.MAX_VALUE}) {
      ByteArrayOutputStream bytes = new ByteArrayOutputStream();
      boolean supported = Wire.probeReconnect(new DataInputStream(new ByteArrayInputStream(send(cursor, 0))),
          new DataOutputStream(bytes));
      assertEquals(cursor == Long.MAX_VALUE, supported);
      assertArrayEquals(send(Long.MAX_VALUE - 1, 0), bytes.toByteArray());
    }
    byte[] invalid = send(Long.MAX_VALUE, 0, new Wire.Item(1, NOW, "test", true));
    assertThrows(IOException.class, () -> Wire.probeReconnect(new DataInputStream(
        new ByteArrayInputStream(invalid)), new DataOutputStream(new ByteArrayOutputStream())));
  }

  @Test public void oneNegotiatedReconnectBitAndNoLatePromotion() throws Exception {
    for (boolean code : new boolean[]{false, true}) {
      Wire.Item copy = new Wire.Item(8, NOW, "test", false, code, true);
      assertEquals(code ? 3 : 1, send(0, 0, copy)[25]);
      for (long age : new long[]{30000, 30001}) {
        ByteArrayOutputStream bytes = new ByteArrayOutputStream();
        boolean marked = Wire.send(new DataOutputStream(bytes), 0, Collections.singletonList(copy),
            5000, true, NOW + age);
        assertEquals(age == 30000, marked);
        assertEquals((marked ? 4 : 1) | (code ? 2 : 0), bytes.toByteArray()[25]);
        if (marked) assertThrows(IOException.class, () -> read(bytes.toByteArray(), 0, 0));
      }
    }
    assertThrows(IllegalArgumentException.class, () -> new Wire.Item(8, NOW, "test", true, true, true));
  }

  @Test public void startupRequiresExactReplyAfterWeeklyNegotiation() throws Exception {
    for (long cursor : new long[]{0, 17, Long.MAX_VALUE - 3, Long.MAX_VALUE}) {
      for (int consent : new int[]{0, 1}) {
        if (cursor == Long.MAX_VALUE && consent == 1) continue;
        byte[] response = Arrays.copyOf(send(cursor, 0), 10);
        response[9] = (byte) consent;
        var bytes = new ByteArrayOutputStream();
        assertEquals(cursor == Long.MAX_VALUE, Wire.probeStartup(
            new DataInputStream(new ByteArrayInputStream(response)), new DataOutputStream(bytes)));
        assertArrayEquals(Arrays.copyOf(send(Long.MAX_VALUE - 3, 0), 10), bytes.toByteArray());
      }
    }
    byte[] exact = Arrays.copyOf(send(Long.MAX_VALUE, 0), 10);
    for (int i = 0; i < exact.length; i++) invalidStartupProbe(Arrays.copyOf(exact, i));
    for (int index : new int[]{0, 8, 9}) {
      byte[] invalid = exact.clone();
      invalid[index] = (byte) (index == 0 ? 255 : 1);
      invalidStartupProbe(invalid);
    }
    invalidStartupProbe(new byte[]{0, 0, 0, 0, 0, 0, 0, 8, 0, 2});
  }

  private static void invalidStartupProbe(byte[] frame) {
    assertThrows(IOException.class, () -> Wire.probeStartup(
        new DataInputStream(new ByteArrayInputStream(frame)), new DataOutputStream(new ByteArrayOutputStream())));
  }

  private static byte[] startupFrame(boolean available, long greeting, boolean marked,
      Wire.Item... items) throws Exception {
    var bytes = new ByteArrayOutputStream();
    assertEquals(marked, Wire.send(new DataOutputStream(bytes), 0, Arrays.asList(items),
        -500, available, NOW, greeting));
    return bytes.toByteArray();
  }

  @Test public void startupRetainsTimeAndIsExclusiveToOneAllowedOrdinaryUpload() throws Exception {
    var permit = new StartupCopy(() -> true);
    long original = NOW - 86400000;
    String text = "https://example.invalid/offline";
    var item = new Wire.Item(19, original, text, false, false, false, permit);
    byte[] frame = startupFrame(true, NOW, true, item);
    assertEquals(8, frame[25]);
    DataInputStream in = new DataInputStream(new ByteArrayInputStream(frame));
    assertEquals(0, in.readLong());
    assertEquals(1, in.readByte());
    assertEquals(19, in.readLong());
    assertEquals(original - 500, in.readLong());
    assertThrows(IOException.class, () -> read(frame, 0, 0));
    assertEquals(1, startupFrame(false, NOW, false, item)[25]);
    assertEquals(1, startupFrame(true, 0, false, item)[25]);
    assertEquals(1, startupFrame(true, original - 1, false, item)[25]);
    assertEquals(1, startupFrame(true, NOW, false, item, new Wire.Item(20, NOW, "later", false))[25]);
    permit.cancel();
    assertEquals(1, startupFrame(true, NOW, false, item)[25]);
  }

  @Test public void startupCannotCarryCodesSecretsOrOtherFlags() throws Exception {
    var permit = new StartupCopy(() -> true);
    for (String text : new String[]{"123456", "示例验证码 123456", "token: example-only",
        "123-456", "123 456", "123456 是你的验证码", "123456 is your verification code"}) {
      assertThrows(IllegalArgumentException.class,
          () -> new Wire.Item(1, NOW - 5000, text, false, false, false, permit));
    }
    for (int mask = 1; mask < 8; mask++) {
      int value = mask;
      assertThrows(IllegalArgumentException.class, () -> new Wire.Item(1, NOW, "test",
          (value & 1) != 0, (value & 2) != 0, (value & 4) != 0, permit));
    }
  }

  @Test public void startupWaitsForClassificationWithoutLettingTheRowBecomeHistoryEarly() throws Exception {
    for (boolean duplicate : new boolean[]{true, false}) {
      var permit = new StartupCopy(() -> true);
      permit.beginRead();
      var item = new Wire.Item(1, NOW - 1000, "ordinary text", false, false, false, permit);
      CountDownLatch started = new CountDownLatch(1);
      FutureTask<byte[]> frame = new FutureTask<>(() -> {
        started.countDown();
        return startupFrame(true, NOW, duplicate, item);
      });
      new Thread(frame).start();
      try {
        assertTrue(started.await(2, TimeUnit.SECONDS));
        assertThrows(TimeoutException.class, () -> frame.get(25, TimeUnit.MILLISECONDS));
        permit.ignored(duplicate);
        assertEquals(duplicate ? 8 : 1, frame.get(2, TimeUnit.SECONDS)[25]);
      } finally {
        frame.cancel(true);
      }
    }
  }

  @Test public void duplicateDuringGrantCanResumeAndCancellationBreaksTheWait() throws Exception {
    for (boolean duplicate : new boolean[]{true, false}) {
      StartupCopy[] permit = new StartupCopy[1];
      CountDownLatch checking = new CountDownLatch(1);
      permit[0] = new StartupCopy(() -> {
        permit[0].beginRead();
        checking.countDown();
        return true;
      });
      var item = new Wire.Item(1, NOW - 1000, "ordinary text", false, false, false, permit[0]);
      FutureTask<byte[]> frame = new FutureTask<>(() -> startupFrame(true, NOW, duplicate, item));
      new Thread(frame).start();
      try {
        assertTrue(checking.await(2, TimeUnit.SECONDS));
        assertThrows(TimeoutException.class, () -> frame.get(25, TimeUnit.MILLISECONDS));
        if (duplicate) permit[0].ignored(true);
        else permit[0].cancel();
        assertEquals(duplicate ? 8 : 1, frame.get(2, TimeUnit.SECONDS)[25]);
      } finally {
        frame.cancel(true);
      }
    }
  }

  private static String fixture(int fill) {
    byte[] value = new byte[32];
    Arrays.fill(value, (byte) fill);
    return Base64.getUrlEncoder().withoutPadding().encodeToString(value);
  }

  private static String invitation(String address, int port) {
    return "tieu://pair/1/" + address + "/" + port + "/" + fixture(1) + "/" + fixture(2);
  }

  private static byte[] send(long cursor, long offset, Wire.Item... items) throws IOException {
    ByteArrayOutputStream bytes = new ByteArrayOutputStream();
    Wire.send(new DataOutputStream(bytes), cursor, Arrays.asList(items), offset);
    return bytes.toByteArray();
  }

  private static Wire.Batch read(byte[] bytes, long cursor, long offset) throws IOException {
    return Wire.receive(new DataInputStream(new ByteArrayInputStream(bytes)), cursor, offset);
  }

  // Construct desktop-style frames independently of Wire.send, including invalid frames.
  private static byte[] frame(long sequence, long stamp, int flag, int size, byte[] text) throws IOException {
    ByteArrayOutputStream bytes = new ByteArrayOutputStream();
    DataOutputStream out = new DataOutputStream(bytes);
    out.writeLong(37);
    out.writeByte(1);
    out.writeLong(sequence);
    out.writeLong(stamp);
    out.writeByte(flag);
    out.writeInt(size);
    out.write(text);
    return bytes.toByteArray();
  }

  @Test public void clampAtYear9999() throws Exception {
    Wire.Item latest = new Wire.Item(1, LAST, "max", true);
    assertEquals(LAST, read(send(1, 300000, latest), 0, 0).items.get(0).createdAt);
    assertEquals(LAST, read(send(1, 0, latest), 0, -300000).items.get(0).createdAt);
  }

  @Test public void offsetIsDesktopMinusPhoneWithinFiveMinutesInclusive() throws Exception {
    assertEquals(0, Wire.clockOffset(NOW, NOW));
    assertEquals(300000, Wire.clockOffset(NOW + 300000, NOW));
    assertEquals(-300000, Wire.clockOffset(NOW, NOW + 300000));
    for (long value : new long[]{0, -1, Long.MIN_VALUE, Long.MAX_VALUE, NOW + 300001, NOW - 300001}) {
      assertThrows(Wire.BadClock.class, () -> Wire.clockOffset(value, NOW));
      assertThrows(Wire.BadClock.class, () -> Wire.clockOffset(NOW, value));
    }
    assertThrows(Wire.BadClock.class, () -> Wire.clockOffset(0, 0));
  }

  @Test public void timestampsUseTheDesktopTimelineWithoutChangingSequenceOrHistory() throws Exception {
    String text = "  离线记录\r\n🌱\t";
    byte[] body = text.getBytes(StandardCharsets.UTF_8);
    for (long offset : new long[]{-300000, -1200, 0, 700, 300000}) {
      byte[] upload = send(37, offset, new Wire.Item(52, NOW, text, true));
      assertArrayEquals(frame(52, NOW + offset, 1, body.length, body), upload);
      Wire.Batch reply = read(frame(52, NOW, 0, body.length, body), 51, offset);
      assertEquals(37, reply.after);
      Wire.Item item = reply.items.get(0);
      assertEquals(52, item.sequence);
      assertEquals(NOW - offset, item.createdAt);
      assertFalse(item.historical);
      assertEquals(text, item.text);
      Wire.Item roundTrip = read(upload, 42, offset).items.get(0);
      assertTrue(roundTrip.historical);
      assertEquals(NOW, roundTrip.createdAt);
    }
  }

  @Test public void epochFloorIsPositiveInBothDirections() throws Exception {
    byte[] low = send(0, -300000, new Wire.Item(1, 100, "old", true));
    assertEquals(1, read(low, 0, 0).items.get(0).createdAt);
    assertEquals(1, read(low, 0, 300000).items.get(0).createdAt);
    assertEquals(LAST, read(send(0, 0, new Wire.Item(1, LAST, "x", true)), 0, 0).items.get(0).createdAt);
  }

  @Test public void reconnectHistoryRemainsHistoricalAcrossGapsAndAnEmptyAck() throws Exception {
    Wire.Item[] offline = new Wire.Item[8];
    for (int i = 0; i < offline.length; i++)
      offline[i] = new Wire.Item(100 + i * 3, NOW - i, "本机 " + i, true);
    byte[] packet = send(5, 2300, offline);
    Wire.Batch restored = read(packet, 99, 2300);
    assertEquals(8, restored.items.size());
    assertEquals(5, restored.after);
    for (int i = 0; i < offline.length; i++) {
      Wire.Item copy = restored.items.get(i);
      assertTrue(copy.historical);
      assertEquals(offline[i].sequence, copy.sequence);
      assertEquals(offline[i].createdAt, copy.createdAt);
      assertEquals(offline[i].text, copy.text);
    }
    assertThrows(IOException.class, () -> read(packet, 100, 2300));
    Wire.Batch heartbeat = read(send(121, 2300), 99, 2300);
    assertEquals(121, heartbeat.after);
    assertTrue(heartbeat.items.isEmpty());
  }

  @Test public void invalidHeadersAndMalformedTextAreNotAccepted() throws Exception {
    byte[] body = {'x'};
    for (long seq : new long[]{-1, 0, 1, 2, Long.MAX_VALUE})
      assertThrows(IOException.class, () -> read(frame(seq, NOW, 0, 1, body), 2, 0));
    for (long time : new long[]{-1, 0, LAST + 1, Long.MAX_VALUE})
      assertThrows(IOException.class, () -> read(frame(3, time, 0, 1, body), 2, 0));
    for (int size : new int[]{-1, 0, 2, 16385, Integer.MAX_VALUE})
      assertThrows(IOException.class, () -> read(frame(3, NOW, 0, size, body), 2, 0));
    assertThrows(IOException.class, () -> read(frame(3, NOW, 2, 1, body), 2, 0));
    assertThrows(IOException.class, () -> read(frame(3, NOW, 0, 1, new byte[]{0}), 2, 0));
    assertThrows(IOException.class, () -> read(frame(3, NOW, 0, 1, new byte[]{(byte) 0xc0}), 2, 0));
    byte[] packet = frame(3, NOW, 0, 1, body);
    for (int length = 0; length < packet.length; length++) {
      byte[] truncated = Arrays.copyOf(packet, length);
      assertThrows(IOException.class, () -> read(truncated, 0, 0));
    }
    packet[8] = 9;
    assertThrows(IOException.class, () -> read(packet, 0, 0));
    packet[8] = 1;
    packet[0] = (byte) 0xff;
    assertThrows(IOException.class, () -> read(packet, 0, 0));
  }

  @Test public void uploadsRejectUnorderedInvalidOrOversizedItems() throws Exception {
    Wire.Item first = new Wire.Item(5, NOW, "five", false);
    assertThrows(IOException.class, () -> send(-1, 0));
    assertThrows(IOException.class, () -> send(0, 0, first, first));
    assertThrows(IOException.class, () -> send(0, 0, first, new Wire.Item(3, NOW, "three", false)));
    assertThrows(IOException.class, () -> Wire.send(new DataOutputStream(new ByteArrayOutputStream()), 0,
        Collections.nCopies(9, first), 0));
    String exact = "字".repeat(5461) + "x";
    assertEquals(exact, read(send(0, 0, new Wire.Item(1, NOW, exact, false)), 0, 0).items.get(0).text);
    for (String text : new String[]{null, "", "a\0b", "\ud800", exact + "x", "a".repeat(16385)})
      assertThrows(IOException.class, () -> send(0, 0, new Wire.Item(5, NOW, text, false)));
  }

  @Test public void onlyCanonicalPrivateInvitationsAreAccepted() throws Exception {
    for (String host : new String[]{"10.0.2.2", "172.16.1.2", "172.31.0.1", "192.168.0.250"}) {
      assertEquals(host, Peer.parse(invitation(host, 1024)).host);
      assertEquals(65535, Peer.parse(invitation(host, 65535)).port);
    }
    for (String host : new String[]{"", "localhost", "example.test", "127.0.0.1", "172.15.0.1",
        "172.32.0.1", "169.254.0.1", "0.0.0.0", "8.8.8.8", "192.168.1.256", "10.1.2",
        "10.02.3.4", "10.1.2.3:80", "::1", "10.1.2.3@other"})
      assertThrows(IOException.class, () -> Peer.parse(invitation(host, 1024)));
    for (int port : new int[]{-1, 0, 80, 1023, 65536})
      assertThrows(IOException.class, () -> Peer.parse(invitation("10.1.2.3", port)));
    String code = invitation("10.0.2.2", 1024);
    String invalidTail = "A".repeat(42) + "B"; // Noncanonical base64url padding bits.
    for (String malformed : new String[]{null, "", code + "/", code + "=", code + "\n",
        code.replace("/1/", "/2/"), code.replace("/1024/", "/01024/"),
        code.replace(fixture(1), invalidTail), code.replace(fixture(2), "-"), code + "?id=5"})
      assertThrows(IOException.class, () -> Peer.parse(malformed));
  }

  @Test public void interruptedPairingKeepsIdentityAndConfirmationDropsInvitation() throws Exception {
    Peer pending = Peer.parse(invitation("192.168.1.2", 39765));
    Peer retry = Peer.restore(pending.save());
    assertArrayEquals(pending.key, retry.key);
    assertArrayEquals(pending.pin, retry.pin);
    assertArrayEquals(pending.invitation, retry.invitation);
    assertEquals(32, retry.key.length);
    Peer bound = Peer.restore(retry.confirmed().save());
    assertNull(bound.invitation);
    assertArrayEquals(retry.key, bound.key);
    assertArrayEquals(retry.pin, bound.pin);
    assertEquals(retry.host, bound.host);
    assertEquals(retry.port, bound.port);
    assertFalse(Arrays.equals(bound.key, Peer.parse(invitation(bound.host, bound.port)).key));
    for (String malformed : new String[]{null, "", pending.save() + "/", pending.save() + "=",
        bound.save().replace("v1/", "v2/"), bound.save().replace(bound.host, "127.0.0.1")})
      assertThrows(IOException.class, () -> Peer.restore(malformed));
  }
}
