package dev.tieu.mobile;

import java.io.BufferedInputStream;
import java.io.BufferedOutputStream;
import java.io.Closeable;
import java.io.DataInputStream;
import java.io.DataOutputStream;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.Socket;
import java.nio.ByteBuffer;
import java.nio.CharBuffer;
import java.nio.charset.StandardCharsets;
import java.security.GeneralSecurityException;
import java.security.MessageDigest;
import java.security.cert.CertificateException;
import java.security.cert.X509Certificate;
import java.util.ArrayList;
import java.util.List;
import javax.net.ssl.SSLContext;
import javax.net.ssl.SSLSocket;
import javax.net.ssl.TrustManager;
import javax.net.ssl.X509TrustManager;

/** One authenticated, bounded, half-duplex connection. UI cancellation can close it at any time. */
final class Wire implements Closeable {
  static final int MAGIC = 0x54535531; // TSU1, big endian
  static final int LIMIT = 16384, BATCH = 8;

  static final class Rejected extends IOException {}

  static final class Item {
    final long sequence, createdAt;
    final String text;
    final boolean historical;
    final boolean code;
    final boolean reconnect;
    final StartupCopy startup;
    Item(long sequence, long createdAt, String text, boolean historical) {
      this(sequence, createdAt, text, historical, false);
    }
    Item(long sequence, long createdAt, String text, boolean historical, boolean code) {
      this(sequence, createdAt, text, historical, code, false);
    }
    Item(long sequence, long createdAt, String text, boolean historical, boolean code, boolean reconnect) {
      this(sequence, createdAt, text, historical, code, reconnect, null);
    }
    Item(long sequence, long createdAt, String text, boolean historical, boolean code, boolean reconnect,
        StartupCopy startup) {
      if ((historical && reconnect) || (startup != null &&
          (historical || reconnect || code || !TextPolicy.allow(text))))
        throw new IllegalArgumentException();
      this.sequence = sequence;
      this.createdAt = createdAt;
      this.text = text;
      this.historical = historical;
      this.code = code;
      this.reconnect = reconnect;
      this.startup = startup;
    }
  }

  static final class Batch {
    final long after;
    final List<Item> items;
    Batch(long after, List<Item> items) { this.after = after; this.items = items; }
  }

  // Each private desktop has a distinct self-signed leaf. Only the full certificate
  // selected out-of-band by the user is trusted. There is no fallback to other CAs.
  @android.annotation.SuppressLint("CustomX509TrustManager")
  private static final class PinnedServer implements X509TrustManager {
    private final byte[] pin;
    PinnedServer(byte[] pin) { this.pin = pin.clone(); }

    @Override public void checkServerTrusted(X509Certificate[] chain, String auth)
        throws CertificateException {
      if (chain == null || chain.length == 0) throw new CertificateException();
      try {
        chain[0].checkValidity();
        byte[] actual = MessageDigest.getInstance("SHA-256").digest(chain[0].getEncoded());
        if (!MessageDigest.isEqual(pin, actual)) throw new CertificateException();
      } catch (GeneralSecurityException e) {
        throw new CertificateException();
      }
    }
    @Override public void checkClientTrusted(X509Certificate[] chain, String auth)
        throws CertificateException { throw new CertificateException(); }
    @Override public X509Certificate[] getAcceptedIssuers() { return new X509Certificate[0]; }
  }

  private final Peer target;
  private final Socket socket = new Socket();
  private DataInputStream input;
  private DataOutputStream output;
  private long desktopOffset, connectedAt, elapsedAt;
  private boolean supportsCodes, supportsReconnect, resumeSent;
  private boolean startupOffered, started;
  private boolean weekProtocol, wantsWeek;
  private int[] lastReport;
  private long reportAfter;

  Wire(Peer target) { this.target = target; }

  Peer connect(int connectTimeoutMs) throws IOException {
    try {
      SSLContext context = SSLContext.getInstance("TLS");
      context.init(null, new TrustManager[]{new PinnedServer(target.pin)}, null);
      socket.setSoTimeout(10000);
      socket.setTcpNoDelay(true);
      socket.connect(new InetSocketAddress(target.host, target.port), connectTimeoutMs);
      SSLSocket tls = (SSLSocket) context.getSocketFactory()
          .createSocket(socket, target.host, target.port, true);
      tls.setSoTimeout(12000);
      tls.setEnabledProtocols(new String[]{"TLSv1.2"});
      try { tls.startHandshake(); }
      catch (javax.net.ssl.SSLHandshakeException e) {
        for (Throwable reason = e; reason != null; reason = reason.getCause())
          if (reason instanceof CertificateException) throw new Rejected();
        throw e;
      }
      input = new DataInputStream(new BufferedInputStream(tls.getInputStream()));
      output = new DataOutputStream(new BufferedOutputStream(tls.getOutputStream()));
      output.writeInt(MAGIC);
      output.writeByte(target.invitation == null ? 0 : 1);
      if (target.invitation != null) output.write(target.invitation);
      output.write(target.key);
      long sent = android.os.SystemClock.elapsedRealtimeNanos();
      output.flush();
      int status = input.readUnsignedByte();
      if (status == 0) throw new Rejected();
      if (status != 1) throw new IOException();
      // The desktop clock is the common wire timeline, not the sort order of the
      // local history. The greeting is stamped after enrollment has committed.
      long serverTime = input.readLong();
      long wall = System.currentTimeMillis();
      elapsedAt = android.os.SystemClock.elapsedRealtime();
      // Count deep sleep as network delay. A stale greeting after wake cannot
      // establish a trustworthy conversion between the two wall clocks.
      long trip = android.os.SystemClock.elapsedRealtimeNanos() - sent;
      // A delayed handshake is not a trustworthy clock sample. Retry with the
      // same phone key even if the desktop already committed the enrollment.
      if (trip < 0 || trip > 1000000000L) throw new IOException();
      // Enrollment also does disk work before stamping its reply. On ordinary
      // connections estimate the local timestamp at the round-trip midpoint.
      connectedAt = wall - (target.invitation == null ? trip / 2000000L : 0);
      desktopOffset = clockOffset(serverTime, connectedAt);
      elapsedAt -= wall - connectedAt;
      supportsCodes = probe(input, output);
      supportsReconnect = supportsCodes && probeReconnect(input, output);
      weekProtocol = supportsReconnect && probeWeek(input, output);
      checkClock();
      return target.confirmed();
    } catch (GeneralSecurityException e) {
      close();
      throw new IOException();
    } catch (IOException | RuntimeException e) {
      close();
      throw e;
    }
  }

  boolean supportsCodes() { return supportsCodes; }
  boolean supportsReconnect() { return supportsReconnect; }
  // No change to the frame. Before 0.1.9 a week-capable PC always marks
  // every pre-greeting item as history, which still takes precedence.
  boolean hasWeekProtocol() { return weekProtocol; }
  long connectedAt() { return connectedAt; }

  private void checkClock() throws IOException {
    long elapsed = android.os.SystemClock.elapsedRealtime() - elapsedAt;
    if (Math.abs(System.currentTimeMillis() - connectedAt - elapsed) > 500) throw new IOException();
  }

  // A real sequence can never reach MAX_VALUE. A TSU1 desktop sees an empty
  // read beyond its queue and replies with its ordinary cursor. Never apply
  // that reply as an acknowledgement, nor send a flagged item to an old peer.
  static boolean probe(DataInputStream in, DataOutputStream out) throws IOException {
    return probe(in, out, Long.MAX_VALUE);
  }

  // Only a code-aware peer can see this second probe. Older versions reply
  // with an ordinary cursor. Discard that result without acknowledging a row.
  static boolean probeReconnect(DataInputStream in, DataOutputStream out) throws IOException {
    return probe(in, out, Long.MAX_VALUE - 1);
  }

  static boolean probeWeek(DataInputStream in, DataOutputStream out) throws IOException {
    return probe(in, out, Long.MAX_VALUE - 2);
  }

  boolean canProbeStartup() {
    return weekProtocol && target.invitation == null && !started;
  }

  void probeStartup() throws IOException {
    if (!canProbeStartup()) throw new IOException();
    started = true;
    startupOffered = probeStartup(input, output);
    checkClock();
  }

  long startupGreeting() { return startupOffered && !resumeSent ? connectedAt : 0; }

  // A week-capable older desktop treats this as an empty page. Discard both
  // the returned cursor and consent byte. Neither is an acknowledgement.
  static boolean probeStartup(DataInputStream in, DataOutputStream out) throws IOException {
    out.writeLong(Long.MAX_VALUE - 3);
    out.writeByte(0);
    out.writeByte(0);
    out.flush();
    long cursor = in.readLong();
    if (cursor < 0 || in.readUnsignedByte() != 0) throw new IOException();
    int report = in.readUnsignedByte();
    if (report > 1 || (cursor == Long.MAX_VALUE && report != 0)) throw new IOException();
    return cursor == Long.MAX_VALUE;
  }

  private static boolean probe(DataInputStream in, DataOutputStream out, long marker) throws IOException {
    out.writeLong(marker);
    out.writeByte(0);
    out.flush();
    long cursor = in.readLong();
    if (cursor < 0 || in.readUnsignedByte() != 0) throw new IOException();
    return cursor == Long.MAX_VALUE;
  }

  // The extension carries a replacement snapshot, never a delta. There is no
  // extra network wake-up, durable outbox or association with a clipboard row.
  static void writeReport(DataOutputStream out, int[] report) throws IOException {
    if (report == null || report.length != 114) {
      out.writeByte(0);
      return;
    }
    out.writeByte(1);
    for (int value : report) out.writeInt(value);
  }

  private void report(WeekRecorder week) throws IOException {
    long now = android.os.SystemClock.elapsedRealtime();
    int[] snapshot = null;
    if (!wantsWeek) {
      lastReport = null;
      reportAfter = 0;
    } else if (now >= reportAfter) {
      // Never retain a pending report for a later send. Recheck consent here.
      int[] current = week.report();
      if (!java.util.Arrays.equals(lastReport, current)) {
        snapshot = current;
        lastReport = current;
      }
      reportAfter = now + 5000;
    }
    writeReport(output, snapshot);
  }

  Batch exchange(long after, List<Item> outgoing, WeekRecorder week) throws IOException {
    started = true;
    checkClock();
    if (!supportsCodes) for (Item item : outgoing) if (item.code) throw new IOException();
    resumeSent |= send(output, after, outgoing, desktopOffset, supportsReconnect && !resumeSent,
        System.currentTimeMillis(), startupGreeting());
    if (weekProtocol) report(week);
    output.flush();
    Batch reply = receive(input, after, desktopOffset);
    if (weekProtocol) {
      int consent = input.readUnsignedByte();
      if (consent > 1) throw new IOException();
      wantsWeek = consent == 1;
    }
    checkClock();
    return reply;
  }

  static long clockOffset(long desktop, long phone) throws IOException {
    if (desktop <= 0 || phone <= 0 || Math.abs(desktop - phone) > 300000) throw new BadClock();
    return desktop - phone;
  }

  static final class BadClock extends IOException {}

  private static long adjusted(long time, long delta) {
    return Math.min(253402300799999L, Math.max(1L, time + delta));
  }

  static void send(DataOutputStream out, long after, List<Item> outgoing, long offset) throws IOException {
    send(out, after, outgoing, offset, false, 0);
  }

  static boolean send(DataOutputStream out, long after, List<Item> outgoing, long offset,
      boolean reconnectAvailable, long now) throws IOException {
    return send(out, after, outgoing, offset, reconnectAvailable, now, 0);
  }

  static boolean send(DataOutputStream out, long after, List<Item> outgoing, long offset,
      boolean reconnectAvailable, long now, long startupGreeting) throws IOException {
    if (after < 0 || outgoing.size() > BATCH) throw new IOException();
    boolean sent = false;
    out.writeLong(after);
    out.writeByte(outgoing.size());
    long previous = 0;
    for (Item item : outgoing) {
      check(previous, item.sequence, item.createdAt, item.text);
      previous = item.sequence;
      ByteBuffer data = StandardCharsets.UTF_8.newEncoder().encode(CharBuffer.wrap(item.text));
      if (data.remaining() > LIMIT) throw new IOException();
      out.writeLong(item.sequence);
      out.writeLong(adjusted(item.createdAt, offset));
      int flag = item.historical ? 1 : 0;
      if (item.startup != null) {
        // Startup and short reconnect are mutually exclusive. If another
        // capture, permission change or retry invalidated the offer, send
        // only the history row. Never relabel it as a new copy.
        boolean eligible = reconnectAvailable && !sent && item.createdAt <= startupGreeting
            && item == outgoing.get(outgoing.size() - 1) && item.startup.authorized();
        flag = eligible ? 8 : 1;
        sent |= eligible;
      } else if (item.reconnect) {
        // Admission may expire while waiting for the database. Never send an
        // unnegotiated or repeated reconnect flag, even on a retried page.
        boolean eligible = reconnectAvailable && !sent && Freshness.recent(item.createdAt, now);
        flag = eligible ? 4 : 1;
        sent |= eligible;
      }
      out.writeByte(flag | (item.code ? 2 : 0));
      out.writeInt(data.remaining());
      if (data.hasArray()) out.write(data.array(), data.arrayOffset() + data.position(), data.remaining());
      else while (data.hasRemaining()) out.writeByte(data.get());
    }
    return sent;
  }

  static Batch receive(DataInputStream in, long since, long offset) throws IOException {
    long after = in.readLong();
    int count = in.readUnsignedByte();
    if (after < 0 || count > BATCH) throw new IOException();
    List<Item> items = new ArrayList<>(count);
    for (int i = 0; i < count; i++) {
      long seq = in.readLong(), time = in.readLong();
      int flag = in.readUnsignedByte(), length = in.readInt();
      if (flag > 1 || length <= 0 || length > LIMIT) throw new IOException();
      byte[] data = new byte[length];
      in.readFully(data);
      String text = StandardCharsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(data)).toString();
      check(since, seq, time, text);
      items.add(new Item(seq, adjusted(time, -offset), text, flag == 1));
      since = seq;
    }
    return new Batch(after, items);
  }

  private static void check(long previous, long seq, long time, String text) throws IOException {
    if (seq <= previous || seq == Long.MAX_VALUE || time <= 0 || time > 253402300799999L
        || text == null || text.isEmpty() || text.length() > LIMIT || text.indexOf(0) >= 0)
      throw new IOException();
  }

  @Override public void close() {
    try { socket.close(); } catch (IOException ignored) {}
  }
}
