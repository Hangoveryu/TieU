using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TieU.ForegroundLab;

public enum RestoreResult { Unchanged, Restored, PreservedNewClipboard, Failed }
public enum Refusal { Access, Unsupported, InvalidData, TooLarge, Changed, Unverifiable }
public sealed class ClipboardRefused(Refusal reason) : Exception
{
  public Refusal Reason { get; } = reason;
}

// 仅供前台实验。调用方串行使用，必须在自己的窗口销毁之前显式检查 Restore 的结果。
public sealed class ClipboardLease : IDisposable
{
  private readonly IntPtr owner;
  private readonly Ledger ledger;
  private readonly Dictionary<uint, Kind> known;
  private readonly List<Block> backup = new();
  private RestoreResult? result;
  private IntPtr publishing;
  private (IntPtr Window, uint Pid, string Token)? armed;

  private ClipboardLease(IntPtr owner)
  {
    Require(OwnedBy(owner, GetCurrentProcessId()), Refusal.Access);
    this.owner = owner;
    ledger = new Ledger(Stamp.Now());
    known = new()
    {
      [1] = Kind.Ansi, [7] = Kind.Oem, [13] = Kind.Unicode, [16] = Kind.Locale,
      [Id("HTML Format")] = Kind.Html, [Id("Rich Text Format")] = Kind.Rtf, [Id("PNG")] = Kind.Png,
      [Id("ExcludeClipboardContentFromMonitorProcessing")] = Kind.Exclude,
      [Id("CanIncludeInClipboardHistory")] = Kind.History,
      [Id("CanUploadToCloudClipboard")] = Kind.Cloud, [Id("Clipboard Viewer Ignore")] = Kind.Ignore
    };
  }

  public static ClipboardLease Acquire(IntPtr owner)
  {
    var lease = new ClipboardLease(owner);
    try
    {
      lease.Locked(() =>
      {
        Require(lease.IsCurrent, Refusal.Changed);
        // 枚举完整列表后才碰数据。注册格式仅允许已知为原始全局内存的项目。
        int available = 32 * 1024 * 1024;
        foreach (var entry in lease.Formats())
        {
          var block = new Block(entry.Id, Read(GetClipboardData(entry.Id), available));
          lease.backup.Add(block);
          available -= block.Bytes.Length;
          Require(ValidBytes(entry.Kind, block.Bytes), Refusal.InvalidData);
          block.Prepare();
        }
        lease.VerifyAll();
        Require(lease.IsCurrent, Refusal.Changed);
      });
      Require(lease.IsCurrent, Refusal.Changed);
      return lease;
    }
    catch
    {
      lease.Dispose();
      throw;
    }
  }

  public bool IsCurrent => !result.HasValue && ledger.Observe(Stamp.Now(), publishing);
  public uint Sequence => IsCurrent ? ledger.Expected.Sequence : 0;

  // publish 必须把传入的 guard 交给实际 Writer，并在持锁写入前核验调用时的序号。
  public async Task<uint> WriteAsync(IntPtr writer, Func<Func<bool>, Task<uint>> publish, Func<bool> allowed)
  {
    if (publishing != IntPtr.Zero || (armed is { } pending && pending.Window != writer) ||
        !OwnedBy(writer, GetCurrentProcessId()) || !IsCurrent || !allowed()) return 0;
    publishing = writer;
    try
    {
      uint sequence = await publish(() => IsCurrent && allowed());
      if (sequence == 0)
      {
        // 写入在 EmptyClipboard 之后超时，严格核验合成 token 后仅取回恢复资格，禁止继续回贴。
        if (armed != null) AcceptExternal();
        else ledger.Observe(Stamp.Now());
        return 0;
      }
      armed = null;
      return ledger.Adopt(new Stamp(sequence, writer), Stamp.Now()) ? sequence : 0;
    }
    finally { publishing = IntPtr.Zero; }
  }

  // 仅限由测试方创建的隔离进程。一次性 token 只能在已知的目标进程和测试进程间传递。
  public string ArmExternal(IntPtr writer, uint writerPid)
  {
    Require(publishing == IntPtr.Zero && armed == null && IsCurrent && OwnedBy(writer, writerPid), Refusal.Access);
    string token = "TieU-" + Guid.NewGuid().ToString("N");
    armed = (writer, writerPid, token);
    return token;
  }

  public uint AcceptExternal()
  {
    if (armed is not { } ticket || result.HasValue || ledger.Revoked) return 0;
    armed = null;
    try
    {
      Stamp receipt = default;
      Locked(() =>
      {
        receipt = Stamp.Now();
        Require(ledger.IsCandidate(receipt, ticket.Window) && OwnedBy(ticket.Window, ticket.Pid), Refusal.Changed);
        var entries = Formats();
        Require(Complete(entries.Select(e => e.Kind), true), Refusal.Unverifiable);
        foreach (var entry in entries)
        {
          byte[] data = Read(GetClipboardData(entry.Id), 1024);
          try { Require(ExactMarker(entry.Kind, data, ticket.Token), Refusal.Unverifiable); }
          finally { Array.Clear(data, 0, data.Length); }
        }
        Require(receipt == Stamp.Now() && OwnedBy(ticket.Window, ticket.Pid), Refusal.Changed);
      });
      return ledger.Adopt(receipt, Stamp.Now()) ? receipt.Sequence : 0;
    }
    catch (ClipboardRefused)
    {
      ledger.Observe(Stamp.Now());
      return 0;
    }
  }

  public RestoreResult Restore()
  {
    if (result.HasValue) return result.Value;
    if (publishing != IntPtr.Zero) throw new InvalidOperationException();
    try
    {
      if (armed != null) AcceptExternal();
      if (!IsCurrent) return Finish(RestoreResult.PreservedNewClipboard);
      if (!ledger.Written) return Finish(RestoreResult.Unchanged);
      bool restored = false;
      Locked(() =>
      {
        // 直到拿到剪贴板锁后再复核。锁前看到的是自己、锁后换成别人时也不允许清空。
        if (!IsCurrent) return;
        Require(EmptyClipboard(), Refusal.Access);
        foreach (var block in backup) block.Transfer();
        VerifyAll();
        restored = true;
      }, 200);
      if (!restored) return Finish(RestoreResult.PreservedNewClipboard);
      // CloseClipboard 会合成格式，再打开后校验实际可读的列表和内容。任何异常都不做第二次清空。
      Stamp after = Stamp.Now();
      Require(after.Owner == owner && after.Sequence != 0 && after.Sequence != ledger.Expected.Sequence, Refusal.Changed);
      Locked(() =>
      {
        Require(after == Stamp.Now(), Refusal.Changed);
        VerifyAll();
        Require(after == Stamp.Now(), Refusal.Changed);
      });
      return Finish(RestoreResult.Restored);
    }
    catch { return Finish(RestoreResult.Failed); }
  }

  private RestoreResult Finish(RestoreResult status)
  {
    result = status;
    foreach (var block in backup) block.Dispose();
    backup.Clear();
    armed = null;
    return status;
  }

  public void Dispose() => Restore();

  private void Locked(Action operation, int attempts = 25)
  {
    while (true)
    {
      Require(OwnedBy(owner, GetCurrentProcessId()), Refusal.Access);
      if (OpenClipboard(owner)) break;
      Require(--attempts > 0, Refusal.Access);
      Thread.Sleep(10);
    }
    try { operation(); }
    finally { Require(CloseClipboard(), Refusal.Access); }
  }

  private List<(uint Id, Kind Kind)> Formats()
  {
    var entries = new List<(uint Id, Kind Kind)>();
    uint previous = 0;
    while (true)
    {
      uint id = EnumClipboardFormats(previous);
      if (id == 0)
      {
        Require(Marshal.GetLastWin32Error() == 0, Refusal.Access);
        break;
      }
      Require(known.TryGetValue(id, out var kind) && entries.Count < known.Count, Refusal.Unsupported);
      entries.Add((id, kind));
      previous = id;
    }
    Require(Complete(entries.Select(e => e.Kind), false), Refusal.Unsupported);
    return entries;
  }

  private void VerifyAll()
  {
    Require(Formats().Select(e => e.Id).SequenceEqual(backup.Select(b => b.Id)), Refusal.Unverifiable);
    foreach (var block in backup) block.Verify(GetClipboardData(block.Id));
  }

  internal enum Kind { Ansi, Oem, Unicode, Locale, Exclude, History, Cloud, Ignore, Html, Rtf, Png }

  internal static bool Complete(IEnumerable<Kind> formats, bool marker)
  {
    var set = new HashSet<Kind>();
    foreach (var kind in formats)
      if (kind is < Kind.Ansi or > Kind.Png || !set.Add(kind)) return false;
    int group = set.Count(k => k <= Kind.Locale);
    return marker ? set.Count == 8 && set.All(k => k <= Kind.Ignore) : group is 0 or 4;
  }

  internal static bool ValidBytes(Kind kind, byte[] data)
  {
    if (data.Length == 0) return false;
    if (kind == Kind.Unicode)
    {
      if ((data.Length & 1) != 0) return false;
      for (int i = 0; i < data.Length; i += 2)
        if (data[i] == 0 && data[i + 1] == 0) return true;
      return false;
    }
    if (kind is Kind.Ansi or Kind.Oem) return Array.IndexOf(data, (byte)0) >= 0;
    if (kind == Kind.Locale) return data.Length is >= 4 and <= 16;
    return kind is >= Kind.Exclude and <= Kind.Png;
  }

  internal static bool ExactMarker(Kind kind, byte[] data, string token)
  {
    if (kind == Kind.Locale) return ValidBytes(kind, data);
    if (kind is >= Kind.Exclude and <= Kind.Ignore) return data.Length is >= 4 and <= 16 && data.All(b => b == 0);
    if (kind is not (Kind.Ansi or Kind.Oem or Kind.Unicode) || !ValidBytes(kind, data)) return false;
    var expected = (kind == Kind.Unicode ? Encoding.Unicode : Encoding.ASCII).GetBytes(token + '\0');
    return data.Length >= expected.Length && data.Take(expected.Length).SequenceEqual(expected) &&
      data.Skip(expected.Length).All(b => b == 0);
  }

  internal readonly record struct Stamp
  {
    internal uint Sequence { get; }
    internal IntPtr Owner { get; }
    internal Stamp(uint sequence, IntPtr owner) { Sequence = sequence; Owner = owner; }
    internal static Stamp Now()
    {
      uint sequence = GetClipboardSequenceNumber();
      IntPtr window = GetClipboardOwner();
      return sequence == GetClipboardSequenceNumber() ? new Stamp(sequence, window) : default;
    }
  }

  internal sealed class Ledger(Stamp initial)
  {
    internal Stamp Expected { get; private set; } = initial;
    internal bool Revoked { get; private set; }
    internal bool Written { get; private set; }

    internal bool Observe(Stamp actual, IntPtr pendingWriter = default)
    {
      // UI 守卫可能恰与后台线程完成写入重叠。这里不授予资格，等回执或完整 token 校验。
      if (IsCandidate(actual, pendingWriter)) return false;
      if (actual.Sequence == 0 || Expected != actual) Revoked = true;
      return !Revoked;
    }

    internal bool IsCandidate(Stamp actual, IntPtr writer) =>
      !Revoked && writer != IntPtr.Zero && actual.Owner == writer &&
      actual.Sequence != 0 && actual.Sequence != Expected.Sequence;

    internal bool Adopt(Stamp receipt, Stamp actual)
    {
      if (receipt != actual || !IsCandidate(actual, receipt.Owner)) Revoked = true;
      if (Revoked) return false;
      Written = true;
      Expected = receipt;
      return true;
    }
  }

  private sealed class Block(uint id, byte[] bytes) : IDisposable
  {
    internal uint Id { get; } = id;
    internal byte[] Bytes { get; } = bytes;
    private IntPtr prepared;

    internal void Prepare()
    {
      prepared = GlobalAlloc(0x0042, (UIntPtr)(uint)Bytes.Length);
      Require(prepared != IntPtr.Zero, Refusal.Unverifiable);
      CopyToPrepared();
      Verify(prepared);
    }

    private void CopyToPrepared()
    {
      IntPtr pointer = GlobalLock(prepared);
      Require(pointer != IntPtr.Zero, Refusal.Unverifiable);
      try { Marshal.Copy(Bytes, 0, pointer, Bytes.Length); }
      finally { GlobalUnlock(prepared); }
    }

    internal void Verify(IntPtr handle)
    {
      byte[] current = Read(handle, Bytes.Length);
      try { Require(Bytes.SequenceEqual(current), Refusal.Unverifiable); }
      finally { Array.Clear(current, 0, current.Length); }
    }

    internal void Transfer()
    {
      Require(SetClipboardData(Id, prepared) != IntPtr.Zero, Refusal.Access);
      prepared = IntPtr.Zero; // Windows 已取得所有权，不能再写入或释放。
    }

    public void Dispose()
    {
      Array.Clear(Bytes, 0, Bytes.Length);
      if (prepared == IntPtr.Zero) return;
      try { CopyToPrepared(); }
      catch (ClipboardRefused) { }
      finally { GlobalFree(prepared); prepared = IntPtr.Zero; }
    }
  }

  private static byte[] Read(IntPtr handle, int limit)
  {
    Require(handle != IntPtr.Zero, Refusal.InvalidData);
    ulong size = GlobalSize(handle).ToUInt64();
    Require(size != 0, Refusal.InvalidData);
    Require(size <= (ulong)limit, Refusal.TooLarge);
    var bytes = new byte[(int)size];
    IntPtr pointer = GlobalLock(handle);
    Require(pointer != IntPtr.Zero, Refusal.InvalidData);
    try { Marshal.Copy(pointer, bytes, 0, bytes.Length); return bytes; }
    catch { Array.Clear(bytes, 0, bytes.Length); throw; }
    finally { GlobalUnlock(handle); }
  }

  private static void Require(bool ok, Refusal reason)
  {
    if (!ok) throw new ClipboardRefused(reason);
  }

  private static bool OwnedBy(IntPtr window, uint pid) => window != IntPtr.Zero && pid != 0 &&
    GetWindowThreadProcessId(window, out uint actual) != 0 && actual == pid;

  private static uint Id(string name)
  {
    uint id = RegisterClipboardFormat(name);
    Require(id != 0, Refusal.Access);
    return id;
  }

  [DllImport("kernel32")] private static extern uint GetCurrentProcessId();
  [DllImport("user32")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
  [DllImport("user32")] private static extern uint GetClipboardSequenceNumber();
  [DllImport("user32")] private static extern IntPtr GetClipboardOwner();
  [DllImport("user32")] private static extern bool OpenClipboard(IntPtr hwnd);
  [DllImport("user32")] private static extern bool CloseClipboard();
  [DllImport("user32")] private static extern bool EmptyClipboard();
  [DllImport("user32")] private static extern IntPtr GetClipboardData(uint format);
  [DllImport("user32")] private static extern IntPtr SetClipboardData(uint format, IntPtr memory);
  [DllImport("user32", SetLastError = true)] private static extern uint EnumClipboardFormats(uint format);
  [DllImport("user32", CharSet = CharSet.Unicode)] private static extern uint RegisterClipboardFormat(string name);
  [DllImport("kernel32")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr size);
  [DllImport("kernel32")] private static extern IntPtr GlobalLock(IntPtr memory);
  [DllImport("kernel32")] private static extern bool GlobalUnlock(IntPtr memory);
  [DllImport("kernel32")] private static extern UIntPtr GlobalSize(IntPtr memory);
  [DllImport("kernel32")] private static extern IntPtr GlobalFree(IntPtr memory);
}
