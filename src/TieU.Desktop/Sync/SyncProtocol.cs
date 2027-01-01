using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Text;
using TieU.Storage;

namespace TieU.Desktop.Sync;

// TSU1. Fixed-width big-endian fields match Android DataInputStream. No type
// names, paths, URLs to visit or actions can be supplied by the sender.
internal static class SyncProtocol
{
  private static readonly UTF8Encoding Utf8 = new(false, true);
  private const int Magic = 0x54535531;
  private const int MaxBytes = 16384;
  // No valid record can have this sequence. Older desktops reply with their
  // ordinary (smaller) receive cursor and an empty page, leaving TSU1 usable.
  public const long CodeProbe = long.MaxValue;
  // Only meaningful directly after CodeProbe. Old desktops return a normal
  // cursor for this empty query, never the reserved CodeProbe response.
  public const long ReconnectProbe = long.MaxValue - 1;
  public const long WeekProbe = long.MaxValue - 2;
  public const long StartupProbe = long.MaxValue - 3;

  public static int[]? ReceiveWeek(BinaryReader input)
  {
    int flag = input.ReadByte();
    if (flag == 0) return null;
    if (flag != 1) throw new InvalidDataException();
    var numbers = new int[WeekDiagnostics.Size];
    for (int i = 0; i < numbers.Length; i++)
      numbers[i] = IPAddress.NetworkToHostOrder(input.ReadInt32());
    return numbers;
  }

  public static byte[] Read(BinaryReader input, int length)
  {
    var data = input.ReadBytes(length);
    if (data.Length != length) throw new EndOfStreamException();
    return data;
  }

  public static (byte[]? Invite, byte[] Key) Hello(BinaryReader input)
  {
    if (IPAddress.NetworkToHostOrder(input.ReadInt32()) != Magic) throw new InvalidDataException();
    int kind = input.ReadByte();
    if (kind > 1) throw new InvalidDataException();
    return (kind == 1 ? Read(input, 32) : null, Read(input, 32));
  }

  public static (long After, SyncText[] Items) Receive(BinaryReader input, bool codesNegotiated,
    bool reconnectNegotiated = false, bool startupNegotiated = false)
  {
    long after = IPAddress.NetworkToHostOrder(input.ReadInt64());
    int count = input.ReadByte();
    if (after < 0 || count > 8 || (after >= StartupProbe && count != 0)) throw new InvalidDataException();
    bool hasReconnect = false;
    var items = count == 0 ? Array.Empty<SyncText>() : new SyncText[count];
    long previous = 0;
    for (int i = 0; i < count; i++)
    {
      long seq = IPAddress.NetworkToHostOrder(input.ReadInt64());
      long time = IPAddress.NetworkToHostOrder(input.ReadInt64());
      int flag = input.ReadByte();
      int length = IPAddress.NetworkToHostOrder(input.ReadInt32());
      bool startup = flag == 8;
      if (startup && (!startupNegotiated || !codesNegotiated || !reconnectNegotiated ||
          hasReconnect || i != count - 1)) throw new InvalidDataException();
      bool reconnect = (flag & 4) != 0;
      if (reconnect && (!reconnectNegotiated || hasReconnect || (flag & 1) != 0))
        throw new InvalidDataException();
      hasReconnect |= reconnect;
      if (seq <= previous || seq == long.MaxValue || time is <= 0 or > 253402300799999L ||
          (!startup && flag > (codesNegotiated ? 6 : 1)) || length is <= 0 or > MaxBytes) throw new InvalidDataException();
      string body = Utf8.GetString(Read(input, length));
      if (body.IndexOf('\0') >= 0 || string.IsNullOrWhiteSpace(body)) throw new InvalidDataException();
      items[i] = new SyncText(seq, time, body, (flag & 1) != 0, verificationCode: (flag & 2) != 0,
        reconnect: reconnect, startup: startup);
      previous = seq;
    }
    return (after, items);
  }

  public static void Send(Stream stream, long cursor, IReadOnlyList<SyncText> items, long connectedAt,
    bool? wantsWeek = null, long resumeSequence = 0)
  {
    if (cursor < 0 || items.Count > 8) throw new InvalidDataException();
    // Coalesce each response into a single TLS write. Never cache after sending.
    using var buffer = new MemoryStream();
    using var output = new BinaryWriter(buffer, Utf8, true);
    output.Write(IPAddress.HostToNetworkOrder(cursor));
    output.Write((byte)items.Count);
    foreach (var item in items)
    {
      byte[] data = Utf8.GetBytes(item.Text);
      if (data.Length is < 1 or > MaxBytes) throw new InvalidDataException();
      output.Write(IPAddress.HostToNetworkOrder(item.Sequence));
      output.Write(IPAddress.HostToNetworkOrder(item.CreatedAt));
      // Preserve the original clock and TSU1 frame. Older week-capable phones
      // still reject any pre-greeting time when updating the system clipboard.
      bool resume = wantsWeek.HasValue && resumeSequence > 0 && item.Sequence == resumeSequence;
      output.Write((byte)(item.Historical || (!resume && item.CreatedAt <= connectedAt) ? 1 : 0));
      output.Write(IPAddress.HostToNetworkOrder(data.Length));
      output.Write(data);
    }
    if (wantsWeek.HasValue) output.Write((byte)(wantsWeek.Value ? 1 : 0));
    buffer.WriteTo(stream);
  }
}
