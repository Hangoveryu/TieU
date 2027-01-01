using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.Services;
using TieU.Storage;

namespace TieU.Desktop.Sync;

/// <summary>Owns the single pairing and its listener. There is no timer, socket or worker when disabled.</summary>
internal sealed class LanSync : IDisposable
{
  private const int ReplaceBudgetMs = 1500;
  private readonly Dispatcher _ui = Dispatcher.CurrentDispatcher;
  private readonly HistorySession _session;
  private readonly object _gate = new();
  private readonly bool _loopback;
  private readonly Predicate<string>? _inbound;
  private volatile SyncIdentity? _identity;
  private volatile SyncListener? _listener;
  private volatile bool _blocked, _disposed, _paired, _online, _invalid, _restoring;
  private bool _linkedBeforeSleep;
  private bool _includeOld;
  private volatile CapturePolicy _filter;
  private sealed class LocalChange(uint sequence, long at, LocalChange? previous)
  {
    public readonly uint Sequence = sequence;
    public readonly long At = at;
    // A delayed render can change the OS generation after a long wait.
    // Preserve only its time origin, never a previous queue authorization.
    public readonly long Started = previous?.At == at ? previous.Started : Stopwatch.GetTimestamp();
    public long Queued;
  }
  private volatile LocalChange? _observed;
  private uint? _startupSequence;
  private bool _waitingForAddress;
  // A Wi-Fi reconnect does not change clipboard ownership. Only the exact
  // generation we wrote for this pairing may replace a verification code.
  private volatile uint _syncedCode;
  private volatile string? _error;
  private volatile string? _receipt;
  private bool _receiptPending;
  public string? Receipt => _receipt;
  private int _version;
  private long _last, _publishAfter, _replaceAfter;
  private readonly Action _history;
  public event Action? Updated;
  public static long Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
  public bool Paired => _paired;
  public bool Invalid => _invalid;
  public bool Enabled => _identity?.Enabled == true && Paired;
  public bool Replace => _identity?.Replace == true;
  public bool Online => _online;
  internal WeekDiagnostics Week { get; }
  public bool Blocked => _blocked || _restoring;
  public string? Code => _listener?.Code;
  public string? Address => _identity?.Address.ToString();
  public long Last => Interlocked.Read(ref _last);
  public string Status => _error ?? (_restoring ? "正在恢复配对" : _blocked ? "已随记录暂停" : Code != null ? "等待手机扫码"
    : !_paired ? "未配对" : !Enabled ? "同步已暂停" : _online ? "已连接" : "等待手机连接");

  internal LanSync(HistorySession session, Action history, bool loopback = false, Predicate<string>? inbound = null)
  {
    _session = session;
    Week = new WeekDiagnostics(session.Files);
    _history = history;
    _loopback = loopback;
    _inbound = inbound;
    _filter = new CapturePolicy(excluded: session.Preferences.Excluded);
    _blocked = session.Preferences.IsPaused;
  }

  public static string[] Addresses() => NetworkInterface.GetAllNetworkInterfaces()
    .Where(n => n.OperationalStatus == OperationalStatus.Up &&
      n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
    .Select(n => n.GetIPProperties())
    .OrderByDescending(p => p.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork))
    .SelectMany(p => p.UnicastAddresses).Where(a => SyncIdentity.IsLan(a.Address))
    .Select(a => a.Address.ToString()).Distinct().ToArray();

  private void Notify() { if (!_disposed) _ui.BeginInvoke(new Action(() => Updated?.Invoke())); }

  public async Task RestoreAsync(uint? startupSequence = null)
  {
    if (_restoring || _disposed || _paired || _identity != null) return;
    _restoring = true;
    int version = _version;
    try
    {
      var identity = await _session.Data.Run(store =>
      {
        var pair = SyncIdentity.Load(_session.Files);
        if (pair != null && (!store.SyncActive || pair.Binding.ToString("N") != store.GetSetting("sync:binding")))
          throw new InvalidDataException();
        return pair;
      });
      if (identity == null || _disposed || version != _version) return;
      _identity = identity;
      _paired = true;
      Week.Restore();
      Restart(startupSequence: startupSequence);
    }
    catch (Exception e)
    {
      if (version != _version || _disposed) return;
      _session.Files.Log("phone.restore", e);
      _invalid = true;
      _error = "配对信息失效，请解除后重试";
    }
    finally { _restoring = false; Notify(); }
  }

  public async Task InviteAsync(string ip, bool includeHistory)
  {
    if (_paired || _invalid || Blocked || _disposed) return;
    var address = IPAddress.Parse(ip);
    if (!_loopback && !Addresses().Contains(ip)) throw new ArgumentException();
    int version = ++_version;
    var identity = await Task.Run(() => SyncIdentity.Create(address));
    lock (_gate)
    {
      if (version != _version || _disposed || _blocked || _paired) return;
      _identity = identity;
      _includeOld = includeHistory;
      Restart();
    }
  }

  private void Restart(long afterWake = 0, uint? startupSequence = null, bool addressRetry = false)
  {
    lock (_gate)
    {
      StopListener();
      _error = null;
      if (!_blocked && !_disposed && _identity?.Enabled == true)
      {
        try
        {
          _listener = new SyncListener(this, _identity, !_paired, _loopback, afterWake);
          if (_paired && Replace) _startupSequence = startupSequence;
          _listener.Start();
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressNotAvailable &&
          _paired && !_loopback)
        {
          // Logon may precede Wi-Fi. Never fall back to an unpaired adapter.
          StopListener();
          _error = "等待配对时的局域网地址恢复";
          try
          {
            NetworkChange.NetworkAddressChanged += AddressChanged;
            _waitingForAddress = true;
            if (Replace) _startupSequence = startupSequence;
            // DHCP may have completed between Bind and the subscription.
            // Recheck once, never spin on an adapter that cannot bind.
            if (!addressRetry) AddressChanged(null, EventArgs.Empty);
          }
          catch (Exception subscription)
          {
            _session.Files.Log("phone.address", subscription);
            _error = "无法监听，联网后请暂停再继续同步";
          }
        }
        catch (Exception e)
        {
          StopListener();
          _session.Files.Log("phone.listen", e);
          _error = "无法监听，请检查局域网地址和端口";
          if (!_paired) _identity = null;
        }
      }
      Notify();
    }
  }

  private void AddressChanged(object? sender, EventArgs args)
  {
    if (_disposed) return;
    _ui.BeginInvoke(new Action(() =>
    {
      lock (_gate)
      {
        if (!_waitingForAddress || _disposed || _blocked || !Enabled) return;
        try
        {
          if (Address is string address && Addresses().Contains(address))
            Restart(startupSequence: _startupSequence, addressRetry: true);
        }
        catch (NetworkInformationException e) { _session.Files.Log("phone.address", e); }
      }
    }));
  }

  private void StopListener()
  {
    if (_waitingForAddress)
    {
      _waitingForAddress = false;
      NetworkChange.NetworkAddressChanged -= AddressChanged;
    }
    _startupSequence = null;
    var old = _listener;
    _listener = null;
    _linkedBeforeSleep = false;
    _observed = null;
    _online = false;
    Week.Disconnect(false);
    FinishPendingReceipt();
    old?.Dispose();
  }

  // A pending candidate belongs only to this connection. Reconnecting cannot
  // complete its final page or turn its history into a live clipboard update.
  private void FinishPendingReceipt()
  {
    if (_receiptPending)
    {
      Week.Count(WeekEvent.InterruptedPage);
      _receipt = $"{DateTime.Now:HH:mm:ss}  仅存历史，连接已中断";
    }
    _receiptPending = false;
  }

  public void Cancel()
  {
    lock (_gate)
    {
      if (_paired || _invalid || _restoring) return;
      _version++;
      StopListener();
      _identity = null;
      _error = null;
      Notify();
    }
  }

  public void Configure(bool enabled, bool replace)
  {
    lock (_gate)
    {
      if (!_paired || _identity == null || _disposed) return;
      var changed = _identity.Options(enabled, replace);
      changed.Save(_session.Files);
      bool restart = Enabled != enabled || _listener == null;
      if (enabled && !Enabled) Interlocked.Exchange(ref _publishAfter, Now);
      if (replace && !Replace) Interlocked.Exchange(ref _replaceAfter, Now);
      if (!enabled || replace != Replace)
      {
        _startupSequence = null;
        _receipt = null;
        _receiptPending = false;
      }
      _identity = changed;
      if (restart) Restart();
      else Notify();
    }
  }

  public void RefreshPolicy()
  {
    _filter = new CapturePolicy(excluded: _session.Preferences.Excluded);
    bool blocked = _session.Suspended || _session.Preferences.IsPaused;
    if (_session.Preferences.IsPaused) _linkedBeforeSleep = false;
    if (_blocked == blocked) return;
    // An OS unlock may precede the phone's first poll. Remember only that
    // this pairing worked, never a pre-lock candidate or a write permit.
    bool wasLinked = _session.Suspended && !_session.Preferences.IsPaused &&
      _listener?.ExchangedWithPhone == true;
    long now = Now;
    if (!blocked) Interlocked.Exchange(ref _publishAfter, now);
    _blocked = blocked;
    if (!_paired && !_invalid) Cancel();
    else if (_paired)
    {
      Restart(!blocked && _linkedBeforeSleep ? now : 0);
      _linkedBeforeSleep = wasLinked;
    }
  }

  public async Task ForgetAsync()
  {
    lock (_gate)
    {
      _version++;
      StopListener();
      _identity = null;
      _paired = false;
      _syncedCode = 0;
      _receipt = null;
      _invalid = true;
      _error = "正在解除配对";
      Interlocked.Exchange(ref _last, 0);
    }
    try
    {
      await _session.Data.Execute(store =>
      {
        if (!Week.Clear()) throw new IOException();
        store.ForgetSync();
        SyncIdentity.Delete(_session.Files);
      });
      _invalid = false;
      _error = null;
    }
    catch { _error = "清理失败，请再次解除配对"; throw; }
    finally { Notify(); }
  }

  public Task<int> IncludeHistoryAsync() => _session.Data.Run(store =>
    Enabled && !_blocked && !_disposed ? store.QueueSyncHistory(AllowHistory) : 0);

  // We cannot reconstruct which privacy policy was active for a source-less
  // old record. Only live capture still has the policy snapshot that vetted it.
  private bool AllowHistory(string text, string source) => source.Length > 0 && Allow(text, source);

  public void Record(ClipStore store, CapturedItem item)
  {
    // A copy may still be queued in the reader when the user resumes sharing.
    if (Enabled && !_blocked && !_disposed && item.CreatedAt > Interlocked.Read(ref _publishAfter)
        && (item.Policy.ProtectSecrets || item.Source.Length > 0)
        && Allow(item.Text!, item.Source))
    {
      RecordCopy(store, item.Text!, item.Source, item.CreatedAt, item.Sequence);
    }
    else store.RecordText(item.Text!, item.Source, item.CreatedAt);
  }

  // Run on the storage queue after the ordinary capture policy checks. Two
  // events can share a millisecond, so bind the durable row to the final
  // clipboard generation observed after any delayed rendering.
  internal void RecordCopy(ClipStore store, string text, string source, long at, uint sequence)
  {
    store.RecordSyncedText(text, source, at);
    var change = _observed;
    if (sequence != 0 && change?.Sequence == sequence && change.At == at)
      Interlocked.Exchange(ref change.Queued, store.SyncOutgoing);
    Week.Count(WeekEvent.Queued);
  }

  internal bool Allow(string text, string source) => Allow(text, source, verificationCode: false);

  private bool Allow(string text, string source, bool verificationCode)
  {
    if (string.IsNullOrWhiteSpace(text) || text.Length > 16384 || Encoding.UTF8.GetByteCount(text) > 16384)
      return false;
    var filter = _filter;
    return !filter.Blocks(source, source) && CapturePolicy.MatchesKind(text, verificationCode);
  }

  internal void Expire(SyncListener listener)
  {
    lock (_gate)
    {
      if (_listener != listener || _paired) return;
      Cancel();
      _error = "二维码已过期，请重新生成";
    }
  }

  internal void Failed(SyncListener listener, Exception error)
  {
    lock (_gate)
    {
      if (listener != _listener) return;
      Week.Count(WeekEvent.TransferError);
      _session.Files.Log("phone.server", error);
      StopListener();
      if (!_paired) _identity = null;
      _error = "连接已中断，请重新开启同步";
      Notify();
    }
  }

  internal void TransferFailed(SyncListener listener, Exception error)
  {
    if (_listener != listener) return;
    Week.Count(WeekEvent.TransferError);
    _session.Files.Log("phone.exchange", error);
    _error = "未能完成同步，等待重试";
    Notify();
  }

  internal void Offline(SyncListener listener)
  {
    lock (_gate)
    {
      if (_listener != listener || !_online) return;
      _online = false;
      Week.Disconnect(true);
      FinishPendingReceipt();
    }
    Notify();
  }

  private bool Current(SyncListener listener) => !_disposed && !_blocked && _listener == listener;

  internal void CancelStartup(SyncListener listener)
  {
    lock (_gate)
      if (Current(listener)) _startupSequence = null;
  }

  internal StartupHandoff? TakeStartup(SyncListener listener, long connectedAt)
  {
    uint? startup;
    lock (_gate)
    {
      if (!Current(listener) || !Enabled || !Replace) return null;
      startup = _startupSequence;
      _startupSequence = null;
    }
    return startup is uint sequence && ClipboardWriter.IsStillEmpty(sequence)
      ? new StartupHandoff(sequence, connectedAt) : null;
  }

  internal void PhoneReport(SyncListener listener, int[] values)
  {
    lock (_gate)
      if (Current(listener) && _paired && Week.Receive(values)) Notify();
  }

  internal void DropLinkForTest(TimeSpan duration)
  {
    if (!_loopback || _listener == null) throw new InvalidOperationException();
    _listener.DropLinkForTest(duration);
  }

  // On the monitor STA, before image decoding, retries or database work.
  // Keep the clipboard generation and its timestamp together, never the body.
  internal void ClipboardChanged(uint sequence, long at)
  {
    if (_paired && _listener != null && !_disposed) _observed = new LocalChange(sequence, at, _observed);
  }

  internal bool Authorize(SyncListener listener, byte[]? invitation, byte[] key)
  {
    lock (_gate)
    {
      var identity = _identity;
      if (!Current(listener) || identity == null) return false;
      if (_paired)
      {
        // A lost first response can be retried only with the device key already bound.
        if (!identity.Matches(key)) return false;
      }
      else
      {
        if (!identity.Matches(invitation) || identity.Matches(key) || key.All(b => b == 0)) return false;
        var bound = identity.Bind(key);
        // An undeletable, readable report must not carry the previous
        // pairing's consent across a new enrollment and subsequent restart.
        if (!Week.Clear()) throw new IOException();
        _session.Data.Execute(s =>
        {
          if (!Current(listener)) throw new OperationCanceledException();
          s.BeginSync(_includeOld, AllowHistory, bound.Binding.ToString("N"));
          bound.Save(_session.Files);
        }).GetAwaiter().GetResult();
        Interlocked.Exchange(ref _publishAfter, Now);
        _identity = bound;
        _paired = true;
        listener.Paired();
      }
      _error = null;
      _online = true;
      Notify();
      return true;
    }
  }

  // Called just before encoding, after any winning phone copy has been
  // written. Neither a deleted tail nor an intermediate full page can promote
  // an older row. Local changes that were never queued still invalidate it.
  internal long ResumeSequence(SyncListener listener, long since, long connectedAt,
    long tail, IReadOnlyList<SyncText> items)
  {
    var change = _observed;
    if (!Current(listener) || change == null || since <= 0 || tail <= 0 || items.Count == 0 ||
        Interlocked.Read(ref change.Queued) != tail) return 0;
    var last = items[items.Count - 1];
    if (last.Sequence != tail || last.Historical || last.CreatedAt != change.At ||
        last.CreatedAt <= since || last.CreatedAt > connectedAt) return 0;
    long elapsed = (Stopwatch.GetTimestamp() - change.Started) * 1000 / Stopwatch.Frequency;
    long now = Now;
    return now >= change.At && now - change.At <= LiveCopies.MaxAge && elapsed <= LiveCopies.MaxAge &&
      LiveCopies.ClockStable(change.At, now, elapsed) && change.Sequence == ClipboardWriter.CurrentSequence
      ? tail : 0;
  }

  internal (long Cursor, IReadOnlyList<SyncText> Items, long Tail) Exchange(
    SyncListener listener, long after, SyncText[] incoming, LiveCopies copies, bool legacyFirst)
  {
    // History still commits after a slow database operation. Limit automatic
    // writes to this page's round trip, independent of wall-clock corrections.
    long deadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * ReplaceBudgetMs / 1000;
    if (!Current(listener)) throw new OperationCanceledException();
    long now = Now;
    uint before = ClipboardWriter.CurrentSequence;
    var consent = _identity;
    var policy = _filter;
    bool hadPending = copies.Pending;
    var result = _session.Data.Run(store =>
    {
      if (!Current(listener)) throw new OperationCanceledException();
      long cutoff = now - _session.Preferences.Days * 86400000L;
      bool Accept(string body, string source, bool verificationCode) =>
        (_inbound == null || _inbound(body)) && Allow(body, source, verificationCode);
      var page = store.MergeSyncPage(incoming, (body, source) => Accept(body, source, false),
        cutoff, now + 300000, (body, source) => Accept(body, source, true), now + LiveCopies.FutureTolerance);
      var items = store.ReadSync(after, Allow, cutoff);
      if (incoming.Length == 0) copies.Startup?.Recheck(store);
      return (page.Count, page.Latest, page.ClockAhead, Cutoff: cutoff, Cursor: store.SyncCursor, Items: items,
        Tail: items.Count == 0 ? 0 : store.SyncOutgoing);
    }).GetAwaiter().GetResult();
    if (!Current(listener)) throw new OperationCanceledException();
    Week.Heartbeat();
    Week.Count(WeekEvent.Incoming, result.Count);
    if (result.Count != 0)
      _ui.BeginInvoke(DispatcherPriority.Background, new Action(() => { if (!_disposed) _history(); }));
    if (!copies.ClockStable()) throw new OperationCanceledException();
    // A final empty page can resolve a previously full batch. Always arbitrate
    // even when this transaction contained only a cursor acknowledgement.
    var change = _observed;
    long observedAt = change != null && change.Sequence == before ? change.At : 0;
    bool enabled = !legacyFirst && consent?.Replace == true && consent == _identity && policy == _filter
      && Stopwatch.GetTimestamp() < deadline;
    long replaceAfter = enabled ? Interlocked.Read(ref _replaceAfter) : long.MaxValue;
    var startup = copies.Startup?.Select(before, replaceAfter == 0 && !result.ClockAhead,
      incoming, result.Latest, result.Items, result.Cutoff);
    var winner = copies.Select(Now, before, observedAt, replaceAfter,
      result.Latest?.Startup == true ? null : result.Latest,
      incoming.Length == ClipStore.SyncBatch, result.Items, result.ClockAhead) ?? startup;
    // Show only the last committed phone receipt. Polls, replays and outbound
    // history must not obscure a skipped update, especially after an empty drain.
    bool receipt = result.Count > 0 || result.Latest?.Startup == true || (hadPending && !copies.Pending);
    if (receipt && consent != null)
    {
      string status;
      WeekEvent outcome = WeekEvent.HistoryOnly;
      SyncWriteStatus? write = null;
      if (!consent.Replace) status = "仅存历史，自动更新已关闭";
      else if (copies.Pending) status = "正在接收，等待最新一条";
      else if (copies.RefreshClock) status = "仅存历史，" + copies.SkipReason;
      else if (legacyFirst || (!hadPending && result.Latest == null)) status = "仅存历史，历史补传";
      else if (!enabled) status = "仅存历史，本次更新已取消";
      else if (winner == null) status = "仅存历史，" + (copies.SkipReason ?? "电脑剪贴板有变化");
      else if (!Allow(winner.Text, "手机", winner.VerificationCode)) status = "仅存历史，隐私保护";
      else status = (write = TryReplace(listener, consent, policy, winner, before, copies, deadline)) switch
      {
        SyncWriteStatus.Updated => winner.Startup ? "已接续手机最后复制的文字" :
          winner.Reconnect ? "重连后已更新电脑剪贴板" : "已更新电脑剪贴板",
        SyncWriteStatus.Changed => "仅存历史，电脑剪贴板有变化",
        SyncWriteStatus.Busy => "仅存历史，电脑剪贴板被占用",
        SyncWriteStatus.Protected => "仅存历史，电脑内容受保护",
        SyncWriteStatus.FileOperation => "仅存历史，保留电脑文件操作",
        SyncWriteStatus.UnknownFormat => "仅存历史，电脑内容格式不支持",
        SyncWriteStatus.UnknownSource => "仅存历史，无法确认电脑内容来源",
        _ => "仅存历史，未能更新电脑剪贴板"
      };
      if (copies.Startup?.Transient == true && !copies.Pending && write != SyncWriteStatus.Updated)
        status = "未接续，已过历史保留期";
      if (!copies.Pending)
      {
        if (write != null)
        {
          outcome = write switch
          {
            SyncWriteStatus.Updated => winner!.Reconnect || winner.Startup ? WeekEvent.Resumed : WeekEvent.Written,
            SyncWriteStatus.Changed => WeekEvent.NewerLocal,
            SyncWriteStatus.Busy => WeekEvent.Busy,
            SyncWriteStatus.Protected or SyncWriteStatus.FileOperation or SyncWriteStatus.UnknownFormat
              or SyncWriteStatus.UnknownSource => WeekEvent.Protected,
            _ => WeekEvent.Failed
          };
          if (write == SyncWriteStatus.Updated && !winner!.Startup && Now - winner.CreatedAt > 15000)
            Week.Count(WeekEvent.SlowWrite);
        }
        else if (consent.Replace)
        {
          if (copies.OutsideTime) outcome = WeekEvent.Timing;
          else if (legacyFirst || (!hadPending && result.Latest == null)) outcome = WeekEvent.HistoryOnly;
          else if (!enabled) outcome = WeekEvent.Failed;
          else if (winner != null) outcome = WeekEvent.Protected;
          else if (copies.SkipReason == null) outcome = WeekEvent.NewerLocal;
        }
        Week.Count(outcome);
      }
      lock (_gate)
      {
        if (Current(listener) && consent == _identity)
        {
          _receiptPending = copies.Pending;
          _receipt = $"{DateTime.Now:HH:mm:ss}  {status}";
        }
      }
    }
    if (copies.Startup?.Accepting == false && !copies.Startup.Pending) copies.Startup = null;
    if (incoming.Length != 0 || result.Items.Count != 0 || Last == 0 || receipt)
    {
      Interlocked.Exchange(ref _last, now);
      Notify();
    }
    return (result.Cursor, result.Items, result.Tail);
  }

  private SyncWriteStatus TryReplace(SyncListener listener, SyncIdentity consent, CapturePolicy policy,
    SyncText item, uint sequence, LiveCopies copies, long deadline)
  {
    try
    {
      using var request = new ClipboardRequest(800);
      var owner = ClipboardWriter.GetOwnerAsync().GetAwaiter().GetResult();
      var (written, status) = ClipboardWriter.WriteSyncedTextAsync(owner, item.Text,
          () => Current(listener) && consent == _identity && policy == _filter &&
            Stopwatch.GetTimestamp() < deadline && copies.ClockStable() &&
            (item.Startup || Now - item.CreatedAt <= LiveCopies.MaxAge),
          sequence, request, policy, allowCodes: sequence != 0 && sequence == _syncedCode, requireEmpty: item.Startup)
        .GetAwaiter().GetResult();
      copies.Written(written);
      if (written != 0 && Current(listener)) _syncedCode = item.VerificationCode ? written : 0;
      return status;
    }
    catch (Exception e)
    {
      _session.Files.Log("phone.replace", e);
      return SyncWriteStatus.Cancelled;
    }
  }

  public void Dispose()
  {
    _disposed = true;
    lock (_gate) StopListener();
    Week.Dispose();
  }
}
