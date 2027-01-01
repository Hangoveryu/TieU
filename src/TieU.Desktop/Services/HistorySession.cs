using System;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.Sync;
using TieU.Input;
using TieU.Storage;

namespace TieU.Desktop.Services;

internal sealed class HistorySession : IDisposable
{
  private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
  private readonly DispatcherTimer _maintenance;
  private readonly DispatcherTimer _resume;
  private readonly ClipboardMonitor _monitor;
  private int _saveNotification;
  private volatile bool _stopped;
  private bool _cleaning;
  private bool _locked;
  private bool _sleeping;
  private int _pauseVersion;
  private DateTime _lastProblem;
  private bool _busy;

  public AppFiles Files { get; }
  public StoreQueue Data { get; }
  public LanSync Phone { get; }
  public Preferences Preferences { get; }
  public AutoStart Startup { get; }
  public FocusCoordinator Focus { get; } = new();
  public GlobalHotKey HotKey { get; } = new();
  public string? ShortcutError { get; private set; }
  public string? ListenerError { get; private set; }
  public bool Suspended => _locked || _sleeping;
  public bool Busy => _busy || Suspended;
  public event Action? Changed;
  public event Action? OptionsChanged;
  public event Action<string>? Issue;

  public HistorySession(AppFiles files, StoreQueue data, Preferences preferences, bool isolatedSync = false)
  {
    Files = files;
    Data = data;
    Preferences = preferences;
    Phone = new LanSync(this, () => Changed?.Invoke(), isolatedSync);
    Startup = new AutoStart(files.Portable);
    _monitor = new ClipboardMonitor(preferences.CapturePolicy, SaveAsync, CaptureFailed);
    _monitor.ClipboardChanged += Phone.ClipboardChanged;
    _maintenance = new DispatcherTimer(DispatcherPriority.ApplicationIdle) { Interval = TimeSpan.FromMinutes(15) };
    _maintenance.Tick += async (_, _) => await CleanAsync();
    _resume = new DispatcherTimer(DispatcherPriority.Normal);
    _resume.Tick += async (_, _) => await CheckResumeAsync();
  }

  public async Task StartAsync(uint? startupSequence = null)
  {
    var binding = StartShortcutAsync();
    var restore = Phone.RestoreAsync(startupSequence);
    Focus.WarmUp();
    _ = ClipboardWriter.GetOwnerAsync();
    await restore;
    if (_stopped) return;
    try { await _monitor.StartAsync(); }
    catch (Exception e)
    {
      Files.Log("listener.start", e);
      ListenerError = "无法接收剪贴板更新，请退出后重启贴友";
      OptionsChanged?.Invoke();
      Issue?.Invoke(ListenerError);
    }
    await binding;
    if (_stopped) return;
    ScheduleResume();
    _maintenance.Start();
    _ = CleanAsync();
  }

  private async Task StartShortcutAsync()
  {
    if (!Preferences.UseWinV)
    {
      if (!Bind(Preferences.Shortcut, out string error)) ShortcutError = error;
      return;
    }
    if (HotKey.EnableWinV(out _)) return;
    // Keep recording usable if the system rejects the optional override.
    Preferences.UseWinV = false;
    ShortcutError = HotKey.TryRegister(Preferences.Shortcut, out _)
      ? "Win+V 不可用，已恢复 " + Preferences.Shortcut
      : "Win+V 和原快捷键均不可用，请重新设置";
    // Match the unchecked switch on the next launch too.
    try { await SaveOptionAsync("use_win_v", "0"); }
    catch (Exception e)
    {
      Files.Log("shortcut.revert", e);
      if (ShortcutError != null) ShortcutError += "。设置未保存，重启时将重试";
    }
  }

  public bool SetWinV(bool enabled, out string error)
  {
    if (enabled)
    {
      if (!HotKey.EnableWinV(out error)) return false;
      ShortcutError = null;
    }
    else
    {
      // Hand Win+V back even if another program took the user's old shortcut.
      HotKey.DisableWinV();
      if (!Bind(Preferences.Shortcut, out error)) ShortcutError = error;
    }
    Preferences.UseWinV = enabled;
    return true;
  }

  public bool Bind(string shortcut, out string error)
  {
    if (!HotKey.TryRegister(shortcut, out error)) return false;
    ShortcutError = null;
    return true;
  }

  public Task SaveOptionAsync(string key, string value) => Data.Execute(s => s.SetSetting(key, value));

  public void ApplyPreferences(bool updateCapture = false)
  {
    if (updateCapture)
    {
      _monitor.Configure(Suspended ? new CapturePolicy(paused: true) : Preferences.CapturePolicy);
      Phone.RefreshPolicy();
      ScheduleResume();
    }
    OptionsChanged?.Invoke();
  }

  private void ScheduleResume()
  {
    _resume.Stop();
    long left = Preferences.PauseUntil - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    if (left > 0 && Preferences.PauseUntil != long.MaxValue)
    {
      _resume.Interval = TimeSpan.FromMilliseconds(Math.Min(left + 20, 60000));
      _resume.Start();
    }
  }

  public async Task PauseAsync(long until)
  {
    int version = ++_pauseVersion;
    long previous = Preferences.PauseUntil;
    // Apply pause now, but leave the existing policy in place until a resume is durable.
    if (until != 0)
    {
      Preferences.PauseUntil = until;
      ApplyPreferences(true);
    }
    try
    {
      await SaveOptionAsync("pause_until", until.ToString(System.Globalization.CultureInfo.InvariantCulture));
      if (_stopped || version != _pauseVersion) return;
      if (until == 0)
      {
        Preferences.PauseUntil = 0;
        ApplyPreferences(true);
      }
    }
    catch (Exception e)
    {
      if (_stopped || version != _pauseVersion) return;
      // A failed pause still applies for this session. Do not quietly resume,
      // including when an automatic resume runs out of disk space.
      if (until == 0 && previous != 0 && !Preferences.IsPaused) Preferences.PauseUntil = long.MaxValue;
      ApplyPreferences(true);
      Files.Log("preferences.pause", e);
      Issue?.Invoke("无法保存暂停状态，请检查数据目录");
    }
  }

  public async Task CheckResumeAsync()
  {
    if (Preferences.PauseUntil != 0 && !Preferences.IsPaused)
    {
      _resume.Stop();
      await PauseAsync(0);
    }
    else ScheduleResume();
  }

  public void Suspend(bool value, bool power)
  {
    bool previous = Suspended;
    if (power) _sleeping = value;
    else _locked = value;
    if (previous == Suspended) return;
    if (Suspended) Focus.Cancel();
    ApplyPreferences(true);
    if (!Suspended) _ = CheckResumeAsync();
  }

  private async Task SaveAsync(CapturedItem item)
  {
    if (_stopped || !_monitor.IsCurrent(item)) return;
    var persisted = await Data.Run(s =>
    {
      if (_stopped || !_monitor.IsCurrent(item)) return false;
      if (item.Text != null) Phone.Record(s, item);
      else if (item.Image != null)
      {
        var image = item.Image;
        s.RecordImage(new ImagePayload(image.Png, image.Thumbnail, image.Width, image.Height),
          item.Source, item.CreatedAt);
      }
      return true;
    }).ConfigureAwait(false);
    if (!persisted || _stopped || Interlocked.Exchange(ref _saveNotification, 1) == 1) return;
    _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
    {
      Interlocked.Exchange(ref _saveNotification, 0);
      if (!_stopped) Changed?.Invoke();
    }));
  }

  private void CaptureFailed(CaptureIssue problem)
  {
    _dispatcher.BeginInvoke(new Action(() =>
    {
      if (_stopped) return;
      if (problem == CaptureIssue.ListenerFailed)
      {
        ListenerError = "记录服务已停止，请重启贴友";
        OptionsChanged?.Invoke();
      }
      if (DateTime.UtcNow - _lastProblem < TimeSpan.FromSeconds(5) && problem != CaptureIssue.ListenerFailed)
        return;
      _lastProblem = DateTime.UtcNow;
      Files.Log("capture." + problem);
      Issue?.Invoke(problem switch
      {
        CaptureIssue.TooLarge => "内容超过大小限制，已跳过",
        CaptureIssue.ClipboardBusy => "剪贴板正忙，本次未记录",
        CaptureIssue.Overloaded => "复制过快，部分内容未记录",
        CaptureIssue.SaveFailed => "写入失败，请检查存储空间",
        CaptureIssue.ListenerFailed => ListenerError!,
        _ => "无法读取此格式，已跳过"
      });
    }));
  }

  public async Task CleanAsync()
  {
    if (_cleaning || _busy || _stopped) return;
    _cleaning = true;
    try
    {
      int deleted = 0, count;
      do
      {
        int days = Preferences.Days;
        long cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds();
        count = await Data.Run(s => s.Expire(cutoff, 128));
        deleted += count;
        if (count > 0) await Task.Delay(15);
      } while (!_stopped && !_busy && count > 0);
      if (_stopped) return;
      if (deleted > 0) Changed?.Invoke();
      await Data.Execute(s => s.Maintain());
    }
    catch (Exception e)
    {
      Files.Log("history.cleanup", e);
      if (!_stopped) Issue?.Invoke("未能清理过期记录，请检查磁盘");
    }
    finally { _cleaning = false; }
  }

  public async Task<ImportResult> ImportAsync(string path)
  {
    if (_busy) throw new InvalidOperationException("已有文件操作正在进行");
    _busy = true;
    try
    {
      string backup = Files.BackupPath("导入前");
      var result = await Data.Run(s => s.Import(path, backup, StoreQueue.RebuildImage));
      var merged = await Data.Run(Preferences.Read);
      // Never replace a live privacy policy with the preferences on disk. Its safety
      // changes (e.g. pause) may have been made while the import was in flight.
      Preferences.Days = merged.Days;
      Preferences.Theme = merged.Theme;
      Preferences.ThemePreset = merged.ThemePreset;
      ApplyPreferences();
      Changed?.Invoke();
      return result;
    }
    finally { _busy = false; }
  }

  public void Dispose()
  {
    if (_stopped) return;
    _stopped = true;
    _monitor.ClipboardChanged -= Phone.ClipboardChanged;
    Phone.Dispose();
    _maintenance.Stop();
    _resume.Stop();
    HotKey.Dispose();
    Focus.Dispose();
    _monitor.Dispose();
  }
}
