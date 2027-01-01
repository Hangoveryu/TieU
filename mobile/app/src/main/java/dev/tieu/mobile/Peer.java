package dev.tieu.mobile;

import java.io.IOException;
import java.security.SecureRandom;
import java.util.Base64;

/** Only IP literals. No discovery, DNS or automatic opening of scanned links. */
final class Peer {
  private static final String PREFIX = "tieu://pair/1/";
  final String host;
  final int port;
  final byte[] pin, invitation, key;

  private Peer(String host, int port, byte[] pin, byte[] invitation, byte[] key) {
    this.host = host;
    this.port = port;
    this.pin = pin;
    this.invitation = invitation;
    this.key = key;
  }

  static Peer parse(String code) throws IOException {
    if (code == null || !code.startsWith(PREFIX) || code.length() > 160) throw new IOException();
    String[] parts = code.substring(PREFIX.length()).split("/", -1);
    if (parts.length != 4) throw new IOException();
    byte[] fresh = new byte[32];
    new SecureRandom().nextBytes(fresh);
    return new Peer(address(parts[0]), port(parts[1]), bytes(parts[2]), bytes(parts[3]), fresh);
  }

  static Peer restore(String saved) throws IOException {
    if (saved == null || saved.length() > 220) throw new IOException();
    String[] parts = saved.split("/", -1);
    if (parts.length != 6 || !parts[0].equals("v1")) throw new IOException();
    return new Peer(address(parts[1]), port(parts[2]), bytes(parts[3]),
        parts[4].isEmpty() ? null : bytes(parts[4]), bytes(parts[5]));
  }

  Peer confirmed() { return new Peer(host, port, pin, null, key); }

  // Never place this value in a Bundle, ordinary preferences, a log or the clipboard.
  String save() {
    return "v1/" + host + "/" + port + "/" + encode(pin) + "/"
        + (invitation == null ? "" : encode(invitation)) + "/" + encode(key);
  }

  private static String address(String host) throws IOException {
    String[] p = host.split("\\.", -1);
    if (p.length != 4) throw new IOException();
    for (String part : p) {
      if (!part.matches("0|[1-9][0-9]{0,2}") || Integer.parseInt(part) > 255) throw new IOException();
    }
    int a = Integer.parseInt(p[0]), b = Integer.parseInt(p[1]);
    if (a == 10 || (a == 172 && b >= 16 && b <= 31) || (a == 192 && b == 168)) return host;
    throw new IOException();
  }

  private static int port(String value) throws IOException {
    if (!value.matches("[1-9][0-9]{3,4}")) throw new IOException();
    int port = Integer.parseInt(value);
    if (port < 1024 || port > 65535) throw new IOException();
    return port;
  }

  private static String encode(byte[] data) {
    return Base64.getUrlEncoder().withoutPadding().encodeToString(data);
  }

  private static byte[] bytes(String value) throws IOException {
    if (!value.matches("[a-zA-Z0-9_-]{43}")) throw new IOException();
    byte[] data = Base64.getUrlDecoder().decode(value);
    if (data.length != 32 || !encode(data).equals(value)) throw new IOException();
    return data;
  }
}
