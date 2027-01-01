using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using TieU.Desktop.Services;

namespace TieU.Desktop.Sync;

// Fixed positions shared with the offline report. Counts refer to committed
// rows or final decisions per batch, not individual user paste attempts.
internal enum WeekEvent
{
  OnlineSeconds, Dropped, Reconnected, Queued, Incoming, Written, Resumed, HistoryOnly,
  NewerLocal, Timing, Protected, Busy, Failed, TransferError, InterruptedPage, SlowWrite
}

internal sealed class WeekDiagnostics : IDisposable
{
  internal const int Fields = 16, Size = 2 + 7 * Fields, Minutes = 7 * 1440;
  private const long Minute = 60000, Day = 1440 * Minute, Window = Minutes * Minute;
  private readonly object _gate = new();
  private readonly WeekFile _file;
  private readonly Func<long> _wall;
  private readonly Func<long> _tick;
  private int[]? _desktop, _phone;
  private Timer? _flush;
  private bool _dropped, _closed, _dirty;
  private long _age, _priorTick, _lastBeat = -1;
  private readonly int[] _fraction = new int[7];

  internal WeekDiagnostics(AppFiles files, Func<long>? wall = null, Func<long>? tick = null)
  {
    _file = new WeekFile(files);
    _wall = wall ?? (() => LanSync.Now);
    _tick = tick ?? (() => (long)(Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency)));
  }

  internal bool Failed { get; private set; }
  internal bool HasRecord { get { lock (_gate) return _desktop != null || Failed; } }

  internal void Restore()
  {
    lock (_gate)
    {
      if (_closed || HasRecord) return;
      try
      {
        (_desktop, _phone) = _file.Load();
        if (_desktop == null) return;
        _age = (long)_desktop[1] * Minute;
        if (_wall() / Minute < _desktop[0] + _desktop[1]) throw new InvalidOperationException();
        _priorTick = _tick();
        Advance();
        if (_dirty) Save();
      }
      catch { _desktop = _phone = null; Failed = true; }
    }
  }

  internal bool Start()
  {
    lock (_gate)
    {
      if (_closed || HasRecord) return false;
      _desktop = new int[Size];
      _desktop[0] = (int)(_wall() / Minute);
      _priorTick = _tick();
      _age = 0;
      Save();
      if (Failed) _desktop = null;
      return !Failed;
    }
  }

  // There is no recurrence or restart extension. The wall clock includes
  // shutdown; elapsed time prevents a backward jump extending a running trial.
  private void Advance()
  {
    if (_desktop == null) return;
    long tick = _tick();
    _age = Math.Max(_age + tick - _priorTick, _wall() - _desktop[0] * Minute);
    _priorTick = tick;
    int progress = (int)(Math.Min(Window, _age) / Minute);
    if (_desktop[1] != progress)
    {
      bool due = _desktop[1] / 5 != progress / 5;
      _desktop[1] = progress;
      if (due) Schedule();
    }
  }

  internal int[]? Snapshot()
  {
    lock (_gate)
    {
      if (_desktop == null || _closed) return null;
      Advance();
      return _phone == null ? (int[])_desktop.Clone() : _desktop.Concat(_phone).ToArray();
    }
  }

  internal bool WantsPhone
  {
    get
    {
      lock (_gate)
      {
        if (_desktop == null || _closed || Failed) return false;
        Advance();
        // Allow the final phone snapshot to arrive late, never extend capture.
        return _age < Window || (_phone != null && _phone[1] < Minutes && _age < Window + 2 * Day);
      }
    }
  }

  // Called only from the authenticated listener. Never add successive phone
  // snapshots together. An old report or a different trial must not replace it.
  internal bool Receive(int[] data)
  {
    lock (_gate)
    {
      if (!WantsPhone || !WeekFile.Valid(data, true)) return false;
      int now = (int)(_wall() / Minute);
      if (data[0] > now + 6 || data[0] + data[1] > now + 6 ||
          data[0] + Minutes <= _desktop![0] || data[0] >= _desktop[0] + Minutes) return false;
      if (_phone != null)
      {
        if (_phone[0] != data[0] || data[1] < _phone[1] || data.SequenceEqual(_phone)) return false;
        for (int i = 2; i < Size; i++) if (data[i] < _phone[i]) return false;
      }
      bool first = _phone == null;
      _phone = (int[])data.Clone();
      Schedule();
      return first || data[1] == Minutes;
    }
  }

  private void Add(int day, WeekEvent kind, int value)
  {
    int index = 2 + day * Fields + (int)kind;
    _desktop![index] += Math.Min(1000000000 - _desktop[index], value);
  }

  internal void Count(WeekEvent kind, int amount = 1)
  {
    lock (_gate)
    {
      if (_closed || _desktop == null || amount <= 0 || kind == WeekEvent.OnlineSeconds) return;
      Advance();
      if (_age >= Window) return;
      Add((int)(_age / Day), kind, amount);
      Schedule();
    }
  }

  // Credit only intervals between two authenticated exchanges. A sleeping PC,
  // a dead socket or a process restart must not create hours of fake uptime.
  internal void Heartbeat()
  {
    lock (_gate)
    {
      if (_desktop == null || _closed) return;
      Advance();
      if (_dropped) { _dropped = false; Count(WeekEvent.Reconnected); }
      long previous = _lastBeat;
      _lastBeat = _age;
      if (previous < 0 || _age - previous > 30000 || previous >= Window) return;
      long end = Math.Min(Window, _age);
      while (previous < end)
      {
        int day = (int)(previous / Day);
        int interval = (int)(Math.Min(end, (day + 1) * Day) - previous);
        int total = _fraction[day] + interval;
        Add(day, WeekEvent.OnlineSeconds, total / 1000);
        _fraction[day] = total % 1000;
        previous += interval;
      }
    }
  }

  internal void Disconnect(bool unexpected)
  {
    lock (_gate)
    {
      if (unexpected && _lastBeat >= 0) Count(WeekEvent.Dropped);
      _dropped = unexpected && (_dropped || _lastBeat >= 0);
      _lastBeat = -1;
    }
  }

  private void Schedule()
  {
    if (_dirty || _closed) return;
    _dirty = true;
    _flush ??= new Timer(_ =>
    {
      lock (_gate) { if (_dirty && !_closed) Save(); }
    }, null, Timeout.Infinite, Timeout.Infinite);
    _flush.Change(2500, Timeout.Infinite);
  }

  private void Save()
  {
    _dirty = false;
    if (_desktop == null) return;
    try { _file.Save(_desktop, _phone); Failed = false; }
    catch { Failed = true; }
  }

  internal bool Clear()
  {
    lock (_gate)
    {
      if (_closed) return false;
      _desktop = _phone = null;
      _dirty = _dropped = false;
      _lastBeat = -1;
      Array.Clear(_fraction, 0, _fraction.Length);
      _flush?.Dispose();
      _flush = null;
      try { _file.Clear(); Failed = false; }
      catch { Failed = true; }
      return !Failed;
    }
  }

  public void Dispose()
  {
    lock (_gate)
    {
      if (_closed) return;
      if (_desktop != null) { Advance(); Save(); }
      _closed = true;
      _flush?.Dispose();
    }
  }
}
