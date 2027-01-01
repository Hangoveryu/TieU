using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using TieU.Capture;
using TieU.Desktop.Services;
using TieU.Desktop.Themes;
using TieU.Input;
using TieU.Storage;

namespace TieU.Desktop.Views;

public partial class SettingsView : UserControl
{
  private MainWindow _panel = null!;
  private HistorySession _session = null!;
  private Preferences Prefs => _session.Preferences;
  private bool _listening;
  private int _pendingSaves;
  private bool _binding;
  private bool _adjustingDays;
  private bool _fileOperation;
  private bool _presetsLoaded;
  internal bool FileOperation => _fileOperation;

  public SettingsView() => InitializeComponent();

  internal void Setup(MainWindow panel, HistorySession session)
  {
    _panel = panel;
    _session = session;
    _session.Phone.Updated += RefreshPhone;
    Version.Text = "贴友   " + typeof(SettingsView).Assembly.GetName().Version.ToString(3) +
      (session.Files.Portable ? "   ·   便携版" : "   ·   Windows x64");
    GeneralTab.IsChecked = true;
    Location.Text = session.Files.DataDirectory;
    FillHelp();
  }

  internal void Open()
  {
    if (!_presetsLoaded) LoadPresets();
    _listening = false;
    if (_fileOperation) DataTab.IsChecked = true;
    else GeneralTab.IsChecked = true;
    Excluded.Text = Prefs.Excluded;
    if (!_fileOperation) DataProgress.Text = "";
    Scroller.ScrollToTop();
    RefreshState();
    var tab = _fileOperation ? DataTab : GeneralTab;
    if (!tab.Focus()) { tab.UpdateLayout(); tab.Focus(); }
  }

  internal void RefreshState()
  {
    AutoPaste.IsChecked = Prefs.AutoPaste;
    WindowPaste.IsEnabled = Prefs.AutoPaste;
    WindowPaste.IsChecked = Prefs.WindowPaste;
    Source.IsChecked = Prefs.RememberSource;
    Images.IsChecked = Prefs.CaptureImages;
    ImageFiles.IsEnabled = Prefs.CaptureImages;
    ImageFiles.IsChecked = Prefs.CaptureImageFiles;
    Protection.IsChecked = Prefs.ProtectSecrets;
    Motion.IsChecked = Prefs.Motion;
    HoverPreview.IsChecked = Prefs.HoverPreview;
    if (Prefs.Theme == "dark") NightTheme.IsChecked = true;
    else if (Prefs.Theme == "light") DayTheme.IsChecked = true;
    else SystemTheme.IsChecked = true;
    foreach (RadioButton option in Presets.Children)
      option.IsChecked = (string)option.Tag == Prefs.ThemePreset;
    string days = Prefs.Days.ToString(CultureInfo.InvariantCulture);
    foreach (RadioButton option in RetentionOptions.Children)
      option.IsChecked = (string)option.Tag == days;
    DowngradeHint.Visibility = Prefs.Days > 5 ? Visibility.Visible : Visibility.Collapsed;

    Pause.Content = Prefs.IsPaused ? "继续记录" : "暂停记录";
    Recording.Text = _session.ListenerError ?? (!Prefs.IsPaused ? "正在记录" :
      Prefs.PauseUntil == long.MaxValue ? "已暂停，等待手动恢复" :
      "暂停至 " + DateTimeOffset.FromUnixTimeMilliseconds(Prefs.PauseUntil).ToLocalTime().ToString("HH:mm"));
    bool active = _session.HotKey.WinVActive;
    UseWinV.IsChecked = active;
    UseWinV.IsEnabled = !_binding;
    WinVHelp.Text = active
      ? "已接管系统面板快捷键。关闭后恢复 " + Prefs.Shortcut + "，退出后交还系统。"
      : "开启后替代系统剪贴板面板，不改变 Windows 历史记录设置。";
    Shortcut.IsEnabled = !_binding && !active;
    Shortcut.Content = _listening ? "请按组合键…" : active ? "Win+V" : Prefs.Shortcut;
    ShortcutHelp.Visibility = !active && (_listening || _session.ShortcutError != null)
      ? Visibility.Visible : Visibility.Collapsed;
    ShortcutHelp.Text = _listening ? "按 Esc 取消。可用 Ctrl+Alt+K 或 F8 等。" :
      _session.ShortcutError ?? "";
    ShortcutHelp.SetResourceReference(ForegroundProperty, !_listening && _session.ShortcutError != null ? "Danger" : "Muted");
    SaveNames.IsEnabled = Excluded.Text != Prefs.Excluded;
    var startup = _session.Startup.Read();
    Startup.IsEnabled = startup is StartupState.Off or StartupState.On or StartupState.DisabledByWindows;
    Startup.IsChecked = startup is StartupState.On or StartupState.DisabledByWindows;
    StartupHint.Text = startup switch
    {
      StartupState.DisabledByWindows => "Windows 已禁用此启动项，可在任务管理器的「启动」中启用。",
      StartupState.ManagedElsewhere => "另一份贴友已配置启动项，这里不会覆盖它。",
      StartupState.Unavailable => _session.Files.Portable ? "便携版不写入系统启动项。" : "无法访问 Windows 启动项。",
      _ => ""
    };
    StartupHint.Visibility = StartupHint.Text == "" ? Visibility.Collapsed : Visibility.Visible;
  }

  private void PageChanged(object sender, RoutedEventArgs e)
  {
    var tab = (RadioButton)sender;
    var page = tab == GeneralTab ? General : tab == PrivacyTab ? Privacy : tab == DataTab ? Data :
      tab == SyncTab ? SyncPage : Help;
    foreach (FrameworkElement section in Sections.Children)
      section.Visibility = section == page ? Visibility.Visible : Visibility.Collapsed;
    Scroller.ScrollToTop();
    if (page == Data) UpdateSize();
  }

  private void UpdateSize()
  {
    try
    {
      var db = _session.Files.Database;
      long bytes = new[] { db, db + "-wal", db + "-shm" }.Select(path => new FileInfo(path))
        .Where(file => file.Exists).Sum(file => file.Length);
      Usage.Text = $"历史库   {bytes / 1048576d:0.##} MiB";
    }
    catch (Exception) { Usage.Text = "无法读取历史库大小"; }
  }

  private void AdjustStartup(object sender, RoutedEventArgs e)
  {
    try { _session.Startup.Set(Startup.IsChecked == true); }
    catch (Exception ex) { _panel.Fail("startup.set", ex, "无法更改启动项"); }
    RefreshState();
  }

  // The store queue persists options in click order. Updating the live policy now prevents
  // a slow backup or another setting from delaying an exclusion or swallowing a second click.
  private async Task<bool> SetAsync(string key, string value, Action apply, bool capture = false)
  {
    if (_fileOperation && !capture) { RefreshState(); return false; }
    _pendingSaves++;
    try
    {
      apply();
      _session.ApplyPreferences(capture);
      await _session.SaveOptionAsync(key, value);
      return true;
    }
    catch (Exception ex)
    {
      _panel.Fail("options.save", ex, "设置仅本次生效，请检查存储空间");
      return false;
    }
    finally { _pendingSaves--; RefreshState(); }
  }

  private async void AdjustSwitch(object sender, RoutedEventArgs e)
  {
    bool enabled = ((CheckBox)sender).IsChecked == true;
    string key = sender == HoverPreview ? "hover_preview" : sender == Motion ? "motion" : sender == Protection ? "protect" :
      sender == Source ? "source" : sender == Images ? "images" :
      sender == ImageFiles ? "image_files" : sender == WindowPaste ? "window_paste" : "paste";
    await SetAsync(key, enabled ? "1" : "0", () =>
    {
      if (sender == Motion) Prefs.Motion = enabled;
      else if (sender == HoverPreview) Prefs.HoverPreview = enabled;
      else if (sender == Protection) Prefs.ProtectSecrets = enabled;
      else if (sender == Source) Prefs.RememberSource = enabled;
      else if (sender == Images) Prefs.CaptureImages = enabled;
      else if (sender == ImageFiles) Prefs.CaptureImageFiles = enabled;
      else
      {
        if (sender == WindowPaste) Prefs.WindowPaste = enabled;
        else Prefs.AutoPaste = enabled;
        if (!enabled) _session.Focus.Cancel();
      }
    }, sender == Protection || sender == Source || sender == Images || sender == ImageFiles);
  }

  private async void PauseClick(object sender, RoutedEventArgs e) =>
    await _session.PauseAsync(Prefs.IsPaused ? 0 : long.MaxValue);

  private void NamesChanged(object sender, TextChangedEventArgs e)
  {
    if (_session != null) SaveNames.IsEnabled = Excluded.Text != Prefs.Excluded;
  }

  private async void ApplyExclusions(object sender, RoutedEventArgs e)
  {
    string names = Excluded.Text;
    try { CapturePolicy.ParseExclusions(names); }
    catch (ArgumentException ex) { _panel.Notify(ex.Message); return; }
    bool saved = await SetAsync("excluded", names, () => Prefs.Excluded = names, true);
    if (saved && Prefs.Excluded == names) _panel.Notify("排除名单已保存");
    else if (!saved) SaveNames.IsEnabled = true;
  }

  private async void ThemeClick(object sender, RoutedEventArgs e)
  {
    string theme = (string)((RadioButton)sender).Tag;
    await SetAsync("theme", theme, () => Prefs.Theme = theme);
  }

  private void LoadPresets()
  {
    // Only decode the six small embedded pictures when settings first opens.
    // The light and dark miniatures share their artwork and use the real palette.
    foreach (RadioButton option in Presets.Children)
    {
      string preset = (string)option.Tag;
      var source = new Uri($"pack://application:,,,/TieU;component/Assets/Themes/{preset}.jpg");
      var brush = new ImageBrush(new BitmapImage(source)) { Stretch = Stretch.UniformToFill };
      brush.Freeze();
      option.Background = brush;
      foreach (string key in new[] { "Paper", "Chrome", "Ink", "Accent" })
      {
        option.Resources["Sample" + key] = Palette.BrushFor(key, preset, false);
        option.Resources["NightSample" + key] = Palette.BrushFor(key, preset, true);
      }
    }
    _presetsLoaded = true;
  }

  private async void PresetClick(object sender, RoutedEventArgs e) =>
    await ApplyPresetAsync(sender == ResetPreset ? SkyPreset : (RadioButton)sender);

  private async void PresetKey(object sender, KeyEventArgs e)
  {
    if (Keyboard.Modifiers != ModifierKeys.None || Keyboard.FocusedElement is not RadioButton option) return;
    int step = e.Key switch
    {
      Key.Left => -1, Key.Right => 1, Key.Up => -Presets.Columns, Key.Down => Presets.Columns, _ => 0
    };
    if (step == 0) return;
    e.Handled = true;
    int count = Presets.Children.Count;
    int index = (Presets.Children.IndexOf(option) + step + count) % count;
    var target = (RadioButton)Presets.Children[index];
    if (target.Focus()) await ApplyPresetAsync(target);
  }

  private async Task ApplyPresetAsync(RadioButton option)
  {
    string preset = (string)option.Tag;
    await SetAsync("theme_preset", preset, () =>
    {
      option.IsChecked = true;
      Prefs.ThemePreset = preset;
    });
  }

  private void RecordShortcut(object sender, RoutedEventArgs e)
  {
    if (_binding || _session.HotKey.WinVActive) return;
    _listening = !_listening;
    if (_listening) Keyboard.Focus(Shortcut);
    RefreshState();
  }

  private void ShortcutBlur(object sender, KeyboardFocusChangedEventArgs e)
  {
    if (!_listening) return;
    _listening = false;
    RefreshState();
  }

  internal bool HandleKey(Key key, ModifierKeys modifiers)
  {
    if (!_listening) return false;
    if (key is Key.Escape or Key.Tab)
    {
      _listening = false;
      RefreshState();
      return key == Key.Escape;
    }
    if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift)
      return true;
    string chord = (modifiers.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") +
      (modifiers.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") +
      (modifiers.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") +
      (key is >= Key.D0 and <= Key.D9 ? (key - Key.D0).ToString() : key.ToString());
    if (modifiers.HasFlag(ModifierKeys.Windows) || !GlobalHotKey.TryNormalize(chord, out string normalized))
    {
      ShortcutHelp.Text = "这个按键无效或已保留。请试试 Ctrl+Alt+K 或 F8，按 Esc 取消。";
      return true;
    }
    _ = ChangeShortcutAsync(normalized);
    return true;
  }

  private async void ToggleWinV(object sender, RoutedEventArgs e)
  {
    bool enable = UseWinV.IsChecked == true;
    _listening = false;
    if (_binding || _fileOperation) { RefreshState(); return; }
    if (!_session.SetWinV(enable, out var error))
    {
      RefreshState();
      _panel.Notify(error);
      return;
    }
    _binding = true;
    RefreshState();
    _session.ApplyPreferences();
    try
    {
      await _session.SaveOptionAsync("use_win_v", enable ? "1" : "0");
      if (error.Length != 0) _panel.Notify("Win+V 已交还系统。原快捷键不可用，请重新设置");
    }
    catch (Exception ex)
    {
      // Do not keep intercepting a system shortcut when consent could not be saved.
      if (enable) _session.SetWinV(false, out _);
      _panel.Fail("options.win-v", ex, enable ? "未能保存，已取消接管" : "已停止接管，重启后请重新确认设置");
    }
    finally
    {
      _binding = false;
      RefreshState();
      _session.ApplyPreferences();
    }
  }

  private async Task ChangeShortcutAsync(string shortcut)
  {
    _listening = false;
    RefreshState();
    if (_binding || _fileOperation) return;
    if (!_session.Bind(shortcut, out string error)) { _panel.Notify(error); return; }
    string old = Prefs.Shortcut;
    _binding = true;
    RefreshState();
    try
    {
      await _session.SaveOptionAsync("shortcut", shortcut);
      Prefs.Shortcut = shortcut;
    }
    catch (Exception ex)
    {
      bool restored = _session.Bind(old, out _);
      if (!restored) Prefs.Shortcut = shortcut;
      _panel.Fail("options.shortcut", ex, restored ? "无法保存，已恢复原快捷键" : "新快捷键仅本次有效");
    }
    finally
    {
      _binding = false;
      RefreshState();
      _session.ApplyPreferences();
    }
  }

  private bool Confirm(string caption, string text) => _panel.Dialog(() =>
    MessageBox.Show(_panel, text, caption, MessageBoxButton.YesNo, MessageBoxImage.Warning,
      MessageBoxResult.No) == MessageBoxResult.Yes);

  private async void DayClick(object sender, RoutedEventArgs e)
    => await ChangeRetentionAsync((string)((RadioButton)sender).Tag, Confirm);

  internal async Task ChangeRetentionAsync(string value, Func<string, string, bool> confirm)
  {
    int days = int.Parse(value, CultureInfo.InvariantCulture);
    if (_adjustingDays || _fileOperation) { RefreshState(); return; }
    _adjustingDays = true;
    RetentionOptions.IsEnabled = false;
    try
    {
      if (days < Prefs.Days)
      {
        long cutoff = DateTimeOffset.UtcNow.AddDays(-days).ToUnixTimeMilliseconds();
        int count = await _session.Data.Run(store => store.CountExpired(cutoff));
        if (!Data.IsVisible || !confirm("缩短保留时间",
          $"改为 {days} 天后，超过 {days * 24} 小时的未置顶记录将自动删除。当前有 {count} 条符合条件，删除后无法撤销。要继续吗？"))
          return;
      }
      // Persist explicit defaults too. Never schedule irreversible work for an unsaved value.
      await _session.SaveOptionAsync("retention_days", value);
      bool shorter = days < Prefs.Days;
      Prefs.Days = days;
      if (shorter) await _session.CleanAsync();
      UpdateSize();
    }
    catch (Exception ex) { _panel.Fail("retention", ex); }
    finally
    {
      _adjustingDays = false;
      RetentionOptions.IsEnabled = true;
      RefreshState();
    }
  }

  private void OpenDirectory(object sender, RoutedEventArgs e)
  {
    try { _session.Files.OpenFolder(); }
    catch (Exception ex) { _panel.Fail("folder", ex, "无法打开数据目录"); }
  }

  private async Task RunFileAsync(string status, Func<Task<string>> action)
  {
    if (_fileOperation) return;
    if (_pendingSaves > 0 || _adjustingDays || _binding)
    {
      _panel.Notify("正在保存设置，请稍后重试");
      return;
    }
    _fileOperation = true;
    // File actions and preference imports are exclusive. Recording, source
    // exclusions and secret filtering must still respond while SQLite is busy.
    Data.IsEnabled = General.IsEnabled = GeneralTab.IsEnabled = false;
    DataProgress.Text = status;
    try { DataProgress.Text = await action(); }
    catch (Exception ex)
    {
      _panel.Fail("files", ex, "数据操作未完成");
      DataProgress.Text = ex switch
      {
        LegacyTextLimitException size => $"未合并。旧库中有单条文字超过 {size.Limit:N0} 个 UTF-16 单元。请保留旧库，先在副本中分拆长文。",
        FileNotFoundException or DirectoryNotFoundException => "文件未找到。请确认数据库和 images\\originals 原图目录在同一文件夹中。",
        InvalidDataException => "校验未通过。请使用完整的数据库备份和未经改动的原图。",
        InvalidOperationException => "操作未完成，请确认文件未被占用，等待历史更新后重试。",
        FormatException or NotSupportedException => "图片或文件格式无法识别。请使用未损坏的原版文件。",
        UnauthorizedAccessException => "无法读写文件，请检查目录权限。",
        IOException => "请确认选择了本地独立备份，旧程序已退出且磁盘空间充足。",
        _ => "数据操作失败，请检查所选文件、剩余空间和目录权限。"
      };
    }
    finally
    {
      _fileOperation = false;
      Data.IsEnabled = General.IsEnabled = GeneralTab.IsEnabled = true;
      UpdateSize();
      RefreshState();
    }
  }

  private async void Backup(object sender, RoutedEventArgs e)
  {
    await RunFileAsync("正在创建并校验备份…", async () =>
    {
      string path = _session.Files.BackupPath("手动");
      await _session.Data.Execute(store => store.Backup(path));
      return "已备份到 Backups\\" + Path.GetFileName(path);
    });
  }

  private async void Import(object sender, RoutedEventArgs e)
  {
    var picker = new Microsoft.Win32.OpenFileDialog
    {
      Title = "选择旧版 clipboard.db 或贴友备份",
      Filter = "贴友数据 (*.db, *.sqlite3)|*.db;*.sqlite3",
      CheckFileExists = true, DereferenceLinks = false, RestoreDirectory = true
    };
    if (!_panel.Dialog(() => picker.ShowDialog(_panel) == true)) return;
    if (!Confirm("合并历史记录",
        "请先退出旧版，保留 clipboard.db 旁的 images\\originals 文件夹。合并前会将当前历史备份到 Backups。原文件保持不变，遇到损坏记录会整批取消。\n\n" +
        "仅空库会继承备份的保留天数。已选过的天数和主题会保留。过期且未置顶的内容将自动清理。确认导入吗？")) return;
    await RunFileAsync("正在校验来源、备份并合并…", async () =>
    {
      var result = await _session.ImportAsync(picker.FileName);
      await _panel.ReloadAsync();
      return $"导入完成，新增 {result.Added} 条，合并 {result.Merged} 条。其中图片 {result.Images} 张，补充设置 {result.Settings} 项。";
    });
  }

  private async void Erase(object sender, RoutedEventArgs e)
  {
    await RunFileAsync("正在检查记录…", async () =>
    {
      var plan = await _session.Data.Run(store => store.PlanClearUnpinned());
      if (plan.Count == 0) return "没有未置顶记录";
      if (!IsVisible || !Confirm("清空未置顶记录",
        $"将删除 {plan.Count} 条未置顶记录和对应图片，操作无法撤销。置顶记录、手动备份和系统剪贴板不受影响。\n\n确认清空吗？"))
        return "";
      int removed;
      try { removed = await _session.Data.Run(store => store.ClearUnpinned(plan)); }
      catch (InvalidOperationException) { return "历史已变化，请重新确认后再清空。"; }
      await _panel.ResetAfterClearAsync();
      return $"已清空 {removed} 条记录";
    });
  }

  private void FillHelp()
  {
    void Group(string title) => Help.Children.Add(new TextBlock
      { Style = (Style)FindResource("Caption"), Text = title });
    void Line(string key, string label)
    {
      var row = new DockPanel { Margin = new Thickness(3, 0, 3, 0) };
      row.Children.Add(new TextBlock { Style = (Style)FindResource("Key"), Text = key, Width = 114 });
      row.Children.Add(new TextBlock { Text = label, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center });
      Help.Children.Add(row);
    }
    Group("定位与查找");
    Line("↑ ↓ / PgUp PgDn", "移动选中项或翻页");
    Line("Ctrl + F", "在历史中查找");
    Line("点击来源", "筛选此来源，再点取消");
    Line("Ctrl + Home", "搜索框为空时回到顶部");
    Line("Alt + 1 … 9", "快选前九项，松开 Alt 执行");
    Line("F5", "更新当前列表");
    Group("复用与管理");
    Line("Enter", "粘贴，目标不可用时仅复制");
    Line("Ctrl + C", "仅复制选中内容");
    Line("F2", "预览，临时编辑或保存图片");
    Line("Ctrl + N", "添加或编辑备注，留空清除");
    Line("拖动", "拖到其他应用，置顶项按住 Shift 拖");
    Line("Ctrl + M", "依次选取文字，Enter 合并");
    Line("Ctrl + Enter", "使用预览中的选区或全文");
    Line("Ctrl + O", "在默认浏览器中打开链接");
    Line("Ctrl + P", "置顶或取消置顶");
    Line("Ctrl + Shift + ↑ ↓", "移动置顶记录，也可直接拖动");
    Line("鼠标中键", "单击删除一条记录");
    Line("Delete", "删除记录，搜索框为空时生效");
    Line("Ctrl + Z", "撤销刚才的删除");
    Line("Ctrl + ,", "打开设置");
    Line("Esc", "取消选择、清除搜索或返回");
  }
}
