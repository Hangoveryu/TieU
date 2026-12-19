using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shell;
using System.Windows.Threading;
using TieU.Desktop.History;
using TieU.Desktop.Services;
using TieU.Desktop.Themes;
using TieU.Input;
using TieU.Storage;

namespace TieU.Desktop;

public partial class MainWindow : Window, INotifyPropertyChanged
{
  [DllImport("user32.dll")]
  private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int width, int height, uint flags);
  [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
  [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

  private readonly HistorySession _session;
  private static readonly TimeSpan UndoWindow = TimeSpan.FromSeconds(6);
  private readonly DispatcherTimer _noticeTimer = new();
  private readonly DispatcherTimer _undoTimer = new();
  private readonly List<long> _chosen = new();
  private IReadOnlyList<ClipItem>? _deleted;
  private Preferences Prefs => _session.Preferences;
  private int _generation;
  private bool _fixed;
  internal bool IsSending => _submission != null;
  private bool _opening;
  private bool _released;
  private bool _altHints;
  private bool _modal;
  private IntPtr _hwnd;
  private FocusTarget? _target;
  internal FocusTarget? DestinationTarget => _target;
  private ContextMenu? _menu;
  private bool CanPaste => Prefs.AutoPaste && _target?.CanPaste == true;
  private bool CanSend(bool image) => CanPaste && !(image && _target!.TextOnly);
  private (FocusTarget? Target, bool Send, bool TextOnly, bool Auto)? _destinationState;
  private bool InHistory => Library.Visibility == Visibility.Visible;
  private bool Animated => Prefs.Motion && SystemParameters.ClientAreaAnimation && !SystemParameters.HighContrast;
  private string _word = "";
  public string Word
  {
    get => _word;
    private set { _word = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Word))); }
  }
  public bool AltHints
  {
    get => _altHints;
    private set
    {
      if (_altHints == value) return;
      _altHints = value;
      PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AltHints)));
    }
  }
  public event PropertyChangedEventHandler? PropertyChanged;

  private readonly Action<string>? _notifyTray;

  internal MainWindow(HistorySession session, Action<string>? notifyTray = null, Action<Uri>? openWeb = null)
  {
    _session = session;
    _notifyTray = notifyTray;
    _openWeb = openWeb ?? OpenDefaultBrowser;
    InitializeComponent();
    // With zero glass, .NET Framework WindowChrome passes this value to the
    // native region as an ellipse diameter. Match the centre of the outline.
    double diameter = 2 * WindowFrame.CornerRadius.TopLeft - WindowFrame.BorderThickness.Left;
    WindowChrome.GetWindowChrome(this).CornerRadius = new CornerRadius(diameter);
    WatchComposition();
    PreviewMouseDown += (_, _) => { _quickId = 0; StopHover(); CancelPress(); };
    // A release over another control does not reach the original row.
    AddHandler(Mouse.MouseUpEvent, new MouseButtonEventHandler((_, _) =>
    {
      if (_selectedAtPress != 0 || _middleId != 0) CancelPress();
    }), true);
    PreviewMouseLeftButtonUp += (_, _) => { if (_preparingDrag) CancelPress(); };
    _hoverDelay.Tick += HoverElapsed;
    DpiChanged += (_, args) =>
    {
      // The popup has its own HWND. Its initial DPI notification must not dismiss itself.
      if (args.OriginalSource != this || args.NewDpi.Equals(args.OldDpi)) return;
      StopHover();
      FitCode();
    };
    SizeChanged += (_, args) => { if (args.OriginalSource == this) StopHover(); };
    Width = Prefs.Width;
    Height = Prefs.Height;
    History.DataContext = this;
    _session.Focus.TargetInvalidated += UpdateTarget;
    _session.OptionsChanged += OptionsApplied;
    _session.Changed += NewContent;
    _noticeTimer.Tick += (_, _) => EndNotice();
    _undoTimer.Tick += (_, _) => { _undoTimer.Stop(); _deleted = null; };
    _debounce.Tick += async (_, _) => { _debounce.Stop(); await ReloadAsync(); };
    _arrival.Tick += CheckArrival;
    _clock.Tick += (_, _) => RefreshClock();
    Preview.Setup(this);
    Options.Setup(this, session);
    _resetting = true;
    All.IsChecked = true;
    _resetting = false;
    OptionsApplied();
    UpdateTarget();
  }

  internal void WarmUp()
  {
    if (_released || IsVisible) return;
    // Realize presentational templates off-screen without creating a flash of an active window.
    WindowFrame.ApplyTemplate();
    WindowFrame.Measure(new Size(Width, Height));
    WindowFrame.Arrange(new Rect(0, 0, Width, Height));
    WindowFrame.UpdateLayout();
    // Let the CLR precompile the WPF input path from a previous run. Do
    // not create an HWND, touch the foreground window or focus the search box.
    try { PrepareInputProvider(); }
    catch (Exception) { /* This is optional on a cold profile. */ }
  }

  [MethodImpl(MethodImplOptions.NoInlining)]
  private static void PrepareInputProvider() => RuntimeHelpers.RunModuleConstructor(
    typeof(System.Windows.Automation.Provider.IValueProvider).Module.ModuleHandle);

  // Border draws its own corners but does not clip its children. The viewport
  // stays fixed while Root translates during the opening animation.
  private void ClipViewport(object sender, SizeChangedEventArgs e)
  {
    double radius = WindowFrame.CornerRadius.TopLeft - WindowFrame.BorderThickness.Left;
    var clip = new RectangleGeometry(new Rect(e.NewSize), radius, radius);
    clip.Freeze();
    ((UIElement)sender).Clip = clip;
  }

  private void WindowReady(object sender, EventArgs e)
  {
    _hwnd = new WindowInteropHelper(this).Handle;
    HwndSource.FromHwnd(_hwnd)?.AddHook(NativeMessage);
    RefreshTheme();
  }

  internal void RefreshTheme()
  {
    if (_hwnd == IntPtr.Zero) return;
    int dark = Palette.Dark ? 1 : 0;
    _ = DwmSetWindowAttribute(_hwnd, 20, ref dark, 4);
  }

  private IntPtr NativeMessage(IntPtr handle, int message, IntPtr w, IntPtr l, ref bool handled)
  {
    if (message == 0x0232 && !_released && IsVisible)
    {
      int width = (int)Math.Round(ActualWidth), height = (int)Math.Round(ActualHeight);
      if (width != Prefs.Width || height != Prefs.Height)
        Dispatcher.BeginInvoke(new Action(() => SaveSize(width, height)));
    }
    return IntPtr.Zero;
  }

  private async void SaveSize(int width, int height)
  {
    if (_released) return;
    try
    {
      await _session.Data.Execute(db =>
      {
        db.SetSetting("width", width.ToString());
        db.SetSetting("height", height.ToString());
      });
      Prefs.Width = width;
      Prefs.Height = height;
    }
    catch (Exception e) { Fail("panel.size", e); }
  }

  internal Task ToggleAsync()
  {
    if (IsVisible && (IsActive || _fixed) || _opening)
    {
      Conceal();
      return Task.CompletedTask;
    }
    return OpenAsync(true);
  }

  internal async Task OpenAsync(bool captureTarget, bool settings = false)
  {
    if (_released || _modal || _session.Suspended || (_session.Busy && !Options.FileOperation)) return;
    if (Options.FileOperation)
    {
      // A user who hid a long import can still reach privacy controls.
      settings = true;
      captureTarget = false;
    }
    CancelSubmission();
    int generation = ++_generation;
    _opening = true;
    try
    {
      // 先记住唤起时的鼠标位置，输入识别慢时也不追着移动中的指针跳屏。
      var pointer = PanelPlacement.CapturePointer();
      if (!captureTarget) _session.Focus.Cancel();
      var original = captureTarget ? GetForegroundWindow() : IntPtr.Zero;
      var target = captureTarget ? await _session.Focus.CaptureAsync(Prefs.AutoPaste && Prefs.WindowPaste) : null;
      if (generation != _generation || _released) return;
      // A slow UIA provider must not open over a different window the user just activated.
      if (captureTarget && (original != GetForegroundWindow() || (target != null && target.Window != original)))
      {
        _session.Focus.Cancel();
        return;
      }
      _target = target;
      ResetView();
      UpdateTarget();
      OptionsApplied();
      if (_hwnd == IntPtr.Zero) _hwnd = new WindowInteropHelper(this).EnsureHandle();
      var rect = PanelPlacement.GetBounds(pointer, Prefs.Width, Prefs.Height, _hwnd);
      SetWindowPos(_hwnd, IntPtr.Zero, rect.X, rect.Y, rect.Width, rect.Height, 0x0014);
      Topmost = _fixed;
      bool appearing = !IsVisible;
      if (appearing) Show();
      _clock.Start();
      Activate();
      if (appearing) AnimateIn(Root);
      if (settings) ShowOptions();
      else FocusSearch();
      await ReloadAsync();
    }
    finally { if (generation == _generation) _opening = false; }
  }

  private void AnimateIn(FrameworkElement element)
  {
    element.BeginAnimation(OpacityProperty, null);
    if (!Animated) return;
    var curve = new CubicEase { EasingMode = EasingMode.EaseOut };
    var duration = TimeSpan.FromMilliseconds(115);
    element.BeginAnimation(OpacityProperty, new DoubleAnimation(.63, 1, duration)
      { EasingFunction = curve, FillBehavior = FillBehavior.Stop });
    if (element.RenderTransform is TranslateTransform transform && !transform.IsFrozen)
      transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(3, 0, duration)
        { EasingFunction = curve, FillBehavior = FillBehavior.Stop });
  }

  private void FocusSearch()
  {
    if (!InHistory || !IsVisible) return;
    Search.Focus();
    Keyboard.Focus(Search);
  }

  private void DragTitle(object sender, MouseButtonEventArgs e)
  {
    if (e.ButtonState != MouseButtonState.Pressed || ButtonAncestor(e.OriginalSource as DependencyObject)) return;
    try { DragMove(); }
    catch (InvalidOperationException) { /* Mouse can be released as the window activates. */ }
  }

  private void ClosingPanel(object? sender, CancelEventArgs e)
  {
    if (_released) return;
    e.Cancel = true;
    Conceal();
  }

  private void HideClick(object sender, RoutedEventArgs e) => Conceal();

  private void LostForeground(object sender, EventArgs e)
  {
    StopHover();
    AltHints = false;
    _quickId = 0;
    CancelPress();
    _composition = null;
    if (!_restoringFocus) CancelSubmission();
    if (_fixed || _released || _modal || IsSending || _session.Busy || _menu?.IsOpen == true) return;
    int generation = _generation;
    Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
    {
      if (!_fixed && !_released && IsVisible && !IsActive && !_modal && !IsSending &&
          !_session.Busy && generation == _generation && _menu?.IsOpen != true) Conceal();
    }));
  }

  internal void Conceal()
  {
    if (_released) return;
    CancelSubmission();
    ++_generation;
    _opening = false;
    _target = null;
    _session.Focus.Cancel();
    _clock.Stop();
    if (IsVisible) Hide();
    ResetView();
  }

  private void ResetView()
  {
    _resetting = true;
    _debounce.Stop();
    _arrival.Stop();
    _query?.Cancel();
    _query = null;
    _quickId = 0;
    _composition = null;
    _interacted = false;
    CancelPress();
    _kind = ClipFilter.All;
    _source = "";
    FilterLabel.Text = "";
    AutomationProperties.SetName(ActiveFilter, "清除筛选");
    _since = 0;
    _chosen.Clear();
    _menu?.SetCurrentValue(ContextMenu.IsOpenProperty, false);
    _menu = null;
    AltHints = false;
    Search.Clear();
    Word = "";
    All.IsChecked = true;
    History.SelectedIndex = -1;
    History.ItemsSource = null;
    _rows?.Dispose();
    _rows = null;
    ShowFoldedPins(0);
    BackToTop.Visibility = Empty.Visibility = Refresh.Visibility = ActiveFilter.Visibility = Visibility.Collapsed;
    Stats.Text = "";
    EndNotice();
    _undoTimer.Stop();
    _deleted = null;
    SetPage(Library);
    _resetting = false;
  }

  private void PinWindow(object sender, RoutedEventArgs e)
  {
    _fixed = !_fixed;
    Topmost = _fixed;
    FixGlyph.Kind = _fixed ? "PinFilled" : "Pin";
    Fix.SetResourceReference(BackgroundProperty, _fixed ? "Pressed" : "Chrome");
    Fix.SetResourceReference(ForegroundProperty, _fixed ? "AccentInk" : "Secondary");
    Fix.ToolTip = _fixed ? "取消固定面板" : "固定面板，连续回贴";
    if (InHistory) FocusSearch();
    Notify(_fixed ? (CanPaste ? "已固定，可连续回贴" : "已固定，切换窗口后仍可使用") : "已取消固定");
  }

  private void UpdateTarget()
  {
    bool image = Preview.Visibility == Visibility.Visible ? Preview.IsImage : Selection?.IsImage == true;
    bool send = CanSend(image);
    bool textOnly = !send && CanPaste;
    var state = (_target, send, textOnly, Prefs.AutoPaste);
    if (_destinationState == state) return;
    _destinationState = state;
    string label = _target == null ? "" : ClipRow.DisplayName(_target.ProcessName);
    if (label == "") label = "原输入框";
    bool windowOnly = send && _target?.WindowOnly == true;
    string target = !send ? "仅复制" : (windowOnly ? "粘贴到窗口 · " : "回贴到 ") + label;
    Destination.Text = target;
    CopyButton.Visibility = send ? Visibility.Visible : Visibility.Collapsed;
    Destination.SetResourceReference(ForegroundProperty, send ? "AccentInk" : "Secondary");
    Destination.ToolTip = windowOnly ? "兼容粘贴到 " + label + "，由原窗口决定哪个输入框接收。Ctrl+C 可仅复制。" :
      send ? "按 Enter 或单击记录，" + target :
      textOnly ? "原输入框只接受文字，图片将复制到剪贴板" :
      Prefs.AutoPaste ? "先点选需要输入的位置，再用快捷键唤起贴友" : "已在设置中关闭自动回贴";
    TargetGlyph.Kind = send ? "ArrowReply" : "Clipboard";
    DefaultAction.Text = windowOnly ? "粘贴" : send ? "回贴" : "复制";
    AutomationProperties.SetName(Commit, send ? target : "复制选中内容");
    Preview.SetTarget(send, target, textOnly, windowOnly);
  }

  private void EnterRow(object sender, MouseEventArgs e)
  {
    if (!Animated || _loading) return;
    if (((FrameworkElement)sender).FindName("Actions") is FrameworkElement actions)
      actions.BeginAnimation(OpacityProperty, new DoubleAnimation(.4, 1, TimeSpan.FromMilliseconds(90))
        { FillBehavior = FillBehavior.Stop });
  }

  private void OptionsApplied()
  {
    bool paused = Prefs.IsPaused;
    PauseIcon.Kind = paused ? "Play" : "PauseCircle";
    PauseButton.ToolTip = paused ? "继续记录" : "暂停记录";
    string? notice = _session.ListenerError ?? _session.ShortcutError;
    if (paused)
      notice = Prefs.PauseUntil == long.MaxValue ? "已暂停记录" :
        "已暂停记录至 " + DateTimeOffset.FromUnixTimeMilliseconds(Prefs.PauseUntil).ToLocalTime().ToString("HH:mm");
    BannerText.Text = notice ?? "";
    BannerAction.Content = paused ? "继续记录" : "查看设置";
    Banner.Visibility = notice != null && InHistory ? Visibility.Visible : Visibility.Collapsed;
    UpdateCommands();
    if (Options.IsVisible) Options.RefreshState();
    if (Empty.IsVisible) UpdateEmpty();
  }

  private async void BannerClick(object sender, RoutedEventArgs e)
  {
    if (Prefs.IsPaused) await _session.PauseAsync(0);
    else ShowOptions();
  }

  private async void PauseClicked(object sender, RoutedEventArgs e)
  {
    if (Prefs.IsPaused) { await _session.PauseAsync(0); return; }
    var menu = CreateMenu(PauseButton);
    AddAction(menu, "暂停 15 分钟", "Clock", () => PauseFor(15));
    AddAction(menu, "暂停 1 小时", "History", () => PauseFor(60));
    AddAction(menu, "暂停至手动恢复", "Pause", () => _session.PauseAsync(long.MaxValue));
    menu.IsOpen = true;
  }

  private Task PauseFor(int minutes) => _session.PauseAsync(DateTimeOffset.UtcNow.AddMinutes(minutes).ToUnixTimeMilliseconds());

  private void SetPage(FrameworkElement page, string title = "贴友")
  {
    StopHover();
    SetToolPage(page);
    bool list = page == Library;
    if (page != Preview) Preview.Clear();
    Library.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
    Preview.Visibility = page == Preview ? Visibility.Visible : Visibility.Collapsed;
    Options.Visibility = page == Options ? Visibility.Visible : Visibility.Collapsed;
    Brand.Visibility = Stats.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
    Back.Visibility = list ? Visibility.Collapsed : Visibility.Visible;
    SettingsButton.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
    PauseButton.Visibility = list ? Visibility.Visible : Visibility.Collapsed;
    Caption.Text = title;
    EndNotice();
    if (IsVisible && !_resetting) AnimateIn(page);
    OptionsApplied();
  }

  private void SettingsClick(object sender, RoutedEventArgs e) => ShowOptions();

  private void ShowOptions()
  {
    if (IsSending || _editing || _session.Suspended || (_session.Busy && !Options.FileOperation) || _modal) return;
    _chosen.Clear();
    _rows?.RefreshChoices();
    SetPage(Options, "设置");
    Options.Open();
  }

  private void BackClick(object sender, RoutedEventArgs e) => ReturnToList();

  internal void ReturnToList()
  {
    if (Options.IsVisible && Options.FileOperation && _session.Busy)
    {
      Notify("正在合并历史，可先隐藏面板或调整隐私");
      return;
    }
    if (_session.Busy || _modal) return;
    CancelSubmission();
    SetPage(Library);
    FocusSearch();
    RefreshClock();
    if (Refresh.Visibility == Visibility.Visible && !KeepOrder) _ = ReloadAsync(automatic: true);
  }

  internal Task ResetAfterClearAsync()
  {
    _deleted = null;
    _undoTimer.Stop();
    return ReloadAsync();
  }

  internal void Notify(string message, bool undo = false)
  {
    if (_released || !IsVisible) return;
    _noticeTimer.Stop();
    ToastLabel.Text = message;
    UndoButton.Visibility = undo ? Visibility.Visible : Visibility.Collapsed;
    Toast.Visibility = Visibility.Visible;
    AnimateIn(Toast);
    _noticeTimer.Interval = undo ? UndoWindow : TimeSpan.FromMilliseconds(Math.Min(6200, Math.Max(1650, 115 * message.Length)));
    _noticeTimer.Start();
  }

  private void EndNotice()
  {
    _noticeTimer.Stop();
    Toast.Visibility = Visibility.Collapsed;
  }

  internal T Dialog<T>(Func<T> show)
  {
    _modal = true;
    try { return show(); }
    finally { _modal = false; }
  }

  internal void Fail(string stage, Exception error, string message = "操作未完成，请稍后重试")
  {
    _session.Files.Log(stage, error);
    Notify(message);
  }

  internal void Release()
  {
    if (_released) return;
    Views.FloatingImageWindow.CloseAll();
    Conceal();
    _released = true;
    _session.Focus.TargetInvalidated -= UpdateTarget;
    _session.OptionsChanged -= OptionsApplied;
    _session.Changed -= NewContent;
    _debounce.Stop();
    _noticeTimer.Stop();
    _undoTimer.Stop();
  }
}
