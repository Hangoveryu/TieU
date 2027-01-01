using System;
using System.Collections.Generic;
using System.Diagnostics;
using TieU.Storage;

namespace TieU.Desktop.Sync;

/// <summary>One authenticated connection. All times are on the desktop UTC timeline.</summary>
internal sealed class LiveCopies
{
  // Only the same listener may reuse this checkpoint. Never retain bodies,
  // consent or a pending write across connections.
  internal sealed class Checkpoint(uint sequence, long desktop, long phone, long at)
  {
    internal readonly uint Sequence = sequence;
    internal readonly long Desktop = desktop, Phone = phone;
    private readonly Stopwatch _elapsed = Stopwatch.StartNew();
    internal bool Valid(long now) => ClockStable(at, now, _elapsed.ElapsedMilliseconds);
  }

  internal const int FutureTolerance = 500;
  internal const int MaxAge = 30000;
  private readonly Stopwatch _clock = Stopwatch.StartNew();
  private readonly long _connectedAt;
  internal bool CanResume { get; }
  private volatile bool _clockChanged;
  private uint _sequence;
  private long _desktopAt, _phoneAt;
  private SyncText? _pending;
  internal StartupHandoff? Startup { get; set; }
  public bool Pending => _pending != null || Startup?.Pending == true;
  public string? SkipReason { get; private set; }
  public bool OutsideTime { get; private set; }
  public bool RefreshClock { get; private set; }

  public LiveCopies(long connectedAt, uint initialSequence, Checkpoint? prior = null)
  {
    _connectedAt = _desktopAt = connectedAt;
    _sequence = initialSequence;
    if (prior == null || !prior.Valid(connectedAt)) return;
    CanResume = true;
    _desktopAt = prior.Desktop;
    _phoneAt = prior.Phone;
    // The first exchange compares the actual sequence with the last observed
    // one, including copies made on the computer while the transport was down.
    _sequence = prior.Sequence;
  }

  public Checkpoint? Disconnect() => ClockStable() && !RefreshClock
    ? new Checkpoint(_sequence, _desktopAt, _phoneAt, LanSync.Now) : null;

  internal static bool ClockStable(long connectedAt, long now, long elapsed) =>
    Math.Abs((now - connectedAt) - elapsed) <= FutureTolerance;

  // A wall-clock adjustment invalidates the offset negotiated at the greeting.
  // Remember a failed check on the writer STA until the listener reconnects.
  public bool ClockStable()
  {
    if (!ClockStable(_connectedAt, LanSync.Now, _clock.ElapsedMilliseconds)) _clockChanged = true;
    return !_clockChanged;
  }

  // Clipboard notifications include the write we just made. Its arrival time
  // is not a new desktop copy and must not beat the next queued phone event.
  public void Written(uint sequence)
  {
    if (sequence != 0) _sequence = sequence;
  }

  public SyncText? Select(long now, uint sequence, long observedAt, long enabledAfter,
    SyncText? latest, bool fullPhonePage, IReadOnlyList<SyncText> desktop, bool clockAhead = false)
  {
    SkipReason = null;
    OutsideTime = clockAhead;
    if (clockAhead)
    {
      _pending = null;
      RefreshClock = true;
      SkipReason = "时间偏差，正在重新校时";
      return null;
    }
    bool unknownChange = sequence != _sequence && observedAt <= 0;
    if (sequence != _sequence)
    {
      _sequence = sequence;
      // If the clipboard changed ahead of the monitor, the copy time is not
      // yet known. Preserve that change rather than guessing that it was old.
      _desktopAt = Math.Max(_desktopAt, unknownChange ? now : observedAt);
    }
    foreach (var item in desktop)
      if (!item.Historical && item.CreatedAt <= now + FutureTolerance)
        _desktopAt = Math.Max(_desktopAt, item.CreatedAt);

    // Same-phone times tie by sequence (the wire and merge are ordered).
    // A desktop copy, by contrast, always wins a tie on both devices.
    long floor = unknownChange ? long.MaxValue : Math.Max(_desktopAt, enabledAfter);
    if (latest != null && !latest.Historical)
    {
      if (now - latest.CreatedAt > MaxAge) { OutsideTime = true; SkipReason = "复制已超过 30 秒"; }
      else if (latest.CreatedAt > now + FutureTolerance) { OutsideTime = true; SkipReason = "两端时间偏差"; }
      else if (latest.Reconnect && !CanResume) SkipReason = "同步会话已改变";
      else if (!latest.Reconnect && latest.CreatedAt <= _connectedAt) SkipReason = "连接前的记录";
      else if (latest.CreatedAt <= enabledAfter) SkipReason = "自动更新开启前的记录";
      else if (latest.CreatedAt < _phoneAt) SkipReason = "已有更晚的手机复制";
      else if (latest.CreatedAt > floor)
      {
        _phoneAt = latest.CreatedAt;
        _pending = latest;
      }
    }
    if (_pending != null && now - _phoneAt > MaxAge)
    {
      OutsideTime = true;
      SkipReason = "复制已超过 30 秒";
    }
    if (sequence == 0 || _phoneAt <= floor || now - _phoneAt > MaxAge || _phoneAt > now + FutureTolerance)
      _pending = null;

    // A full page in either direction may hide a newer copy. Retain at most
    // one candidate until the drain, including an empty final page.
    if (fullPhonePage || desktop.Count == ClipStore.SyncBatch) return null;
    var winner = _pending;
    _pending = null;
    return winner;
  }
}
