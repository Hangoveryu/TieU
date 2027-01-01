using System;
using System.ComponentModel;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;
using TieU.Desktop.Services;
using TieU.Desktop.Themes;

namespace TieU.Desktop;

public partial class App : Application
{
  private AppFiles _files = null!;
  private StoreQueue? _data;
  private HistorySession? _session;
  private Tray? _tray;
  private MainWindow? _panel;
  private bool _quiet;
  private uint? _startupSequence;
  private bool _exiting;
  private int _pending;
  private bool _subscribed;

  internal int RunDesktop(AppFiles files, bool quiet, EventWaitHandle activate, StoreQueue data,
    uint? startupSequence = null)
  {
    _files = files;
    _data = data;
    _quiet = quiet;
    _startupSequence = startupSequence;
    var wait = ThreadPool.RegisterWaitForSingleObject(activate, (_, _) =>
    {
      Interlocked.Exchange(ref _pending, 1);
      Dispatcher.BeginInvoke(new Action(() =>
      {
        if (_panel != null && Interlocked.Exchange(ref _pending, 0) != 0) ShowFromTray();
      }));
    }, null, -1, false);
    try { return Run(); }
    finally { wait.Unregister(null); }
  }

  protected override async void OnStartup(StartupEventArgs e)
  {
    base.OnStartup(e);
    try
    {
      var preferences = await _data!.Ready;
      if (_exiting) return;
      _session = new HistorySession(_files, _data, preferences);
      _session.Issue += Report;
      _session.HotKey.Pressed += () => Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(Summon));
      _subscribed = true;
      SystemEvents.PowerModeChanged += PowerMode;
      SystemEvents.SessionSwitch += SessionChanged;
      var start = _session.StartAsync(_startupSequence);
      // The listener needs persisted privacy settings but does not need WPF templates.
      InitializeComponent();
      Palette.Apply(preferences.Theme, preferences.ThemePreset);
      _tray = new Tray(_session, ShowFromTray, () => OpenSettings(), () => _ = ExitAsync());
      _panel = new MainWindow(_session, _tray.Notify);
      MainWindow = _panel;
      _session.OptionsChanged += UpdateTheme;
      SystemEvents.UserPreferenceChanged += SystemThemeChanged;
      SystemParameters.StaticPropertyChanged += SystemParametersChanged;
      await start;
      if (_exiting) return;
      if (!_quiet || Interlocked.Exchange(ref _pending, 0) != 0) await _panel.OpenAsync(false);
      else
      {
        if (_session.ShortcutError != null) _tray.Notify(_session.ShortcutError);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() => _panel?.WarmUp()));
      }
    }
    catch (Exception ex)
    {
      _files.Log("launch", ex);
      if (!_quiet)
      {
        var answer = MessageBox.Show("无法打开贴友。请检查数据目录的权限、磁盘空间和程序文件。\n\n" +
          "贴友不会用空库覆盖原文件。要打开数据目录查看备份吗？", "贴友 · 启动失败",
          MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes)
        {
          try { _files.OpenFolder(); } catch (Exception folderError) { _files.Log("folder", folderError); }
        }
      }
      await ExitAsync(1);
    }
  }

  private void UpdateTheme()
  {
    if (_session == null || _exiting) return;
    Palette.Apply(_session.Preferences.Theme, _session.Preferences.ThemePreset);
    _panel?.RefreshTheme();
  }

  private void SystemThemeChanged(object sender, UserPreferenceChangedEventArgs e) =>
    Dispatcher.BeginInvoke(new Action(UpdateTheme));

  private void SystemParametersChanged(object? sender, PropertyChangedEventArgs args)
  {
    if (args.PropertyName == nameof(SystemParameters.HighContrast))
      Dispatcher.BeginInvoke(new Action(UpdateTheme));
  }

  private void SessionChanged(object sender, SessionSwitchEventArgs args)
  {
    if (args.Reason is SessionSwitchReason.SessionLock or SessionSwitchReason.SessionUnlock)
      Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
        Suspend(args.Reason == SessionSwitchReason.SessionLock, false)));
  }

  private void PowerMode(object sender, PowerModeChangedEventArgs args)
  {
    if (args.Mode is PowerModes.Resume or PowerModes.Suspend)
      Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() => Suspend(args.Mode == PowerModes.Suspend, true)));
  }

  private void Suspend(bool value, bool power)
  {
    if (_exiting) return;
    if (value)
    {
      Views.FloatingImageWindow.CloseAll();
      _panel?.Conceal();
    }
    _session?.Suspend(value, power);
    if (_session?.Suspended == false) _ = _session.CleanAsync();
  }

  private async void Summon()
  {
    if (_exiting || _panel == null) return;
    try { await _panel.ToggleAsync(); }
    catch (Exception e) { _files.Log("hotkey", e); Report("无法唤起面板"); }
  }

  private async void ShowFromTray()
  {
    if (_exiting || _panel == null) return;
    try { await _panel.OpenAsync(false); }
    catch (Exception e) { _files.Log("show", e); Report("无法打开面板"); }
  }

  private async void OpenSettings()
  {
    if (_exiting || _panel == null) return;
    try { await _panel.OpenAsync(false, true); }
    catch (Exception e) { _files.Log("settings", e); Report("无法打开设置"); }
  }

  private void Report(string message)
  {
    if (_exiting) return;
    if (_panel?.IsVisible == true) _panel.Notify(message);
    else if (_session?.ListenerError != null || message.Contains("写入失败") || message.Contains("无法保存"))
      _tray?.Notify(message);
  }

  private async Task ExitAsync(int code = 0)
  {
    if (_exiting) return;
    _exiting = true;
    Release();
    if (_data != null)
    {
      try { await _data.CloseAsync(); }
      catch (Exception e) { _files.Log("shutdown", e); code = 1; }
    }
    Shutdown(code);
  }

  private void Release()
  {
    if (_subscribed)
    {
      _subscribed = false;
      SystemEvents.UserPreferenceChanged -= SystemThemeChanged;
      SystemEvents.PowerModeChanged -= PowerMode;
      SystemEvents.SessionSwitch -= SessionChanged;
      SystemParameters.StaticPropertyChanged -= SystemParametersChanged;
    }
    _panel?.Release();
    _tray?.Dispose();
    _session?.Dispose();
    _panel = null;
    _tray = null;
    _session = null;
  }

  protected override void OnExit(ExitEventArgs e)
  {
    _exiting = true;
    Release();
    base.OnExit(e);
  }
}
