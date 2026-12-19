using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using TieU.Desktop.History;
using TieU.Storage;

namespace TieU.Desktop;

public partial class MainWindow
{
  private readonly DispatcherTimer _debounce = new() { Interval = TimeSpan.FromMilliseconds(85) };
  private readonly DispatcherTimer _arrival = new() { Interval = TimeSpan.FromMilliseconds(85) };
  private readonly DispatcherTimer _clock = new(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(30) };
  private CancellationTokenSource? _query;
  private ClipFilter _kind;
  private long _since;
  private string _source = "";
  private bool _resetting;
  private bool _loading;
  private bool _loadError;
  private bool _interacted;
  private PagedHistory? _rows;
  private bool Filtered => _kind != ClipFilter.All || _source.Length != 0 || _since != 0 || Search.Text.Length != 0;
  private ClipRow? Selection => _loading || _loadError || !InHistory ? null : History.SelectedItem as ClipRow;

  private void SearchChanged(object sender, TextChangedEventArgs e)
  {
    if (Hint == null) return;
    Hint.Visibility = Search.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible;
    ClearSearch.Visibility = Search.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    if (_resetting) return;
    CancelSubmission();
    _arrival.Stop();
    _query?.Cancel();
    _loading = true;
    CancelPress();
    _debounce.Stop();
    // 清空条件尽快恢复历史，同一次输入产生的文本变更仍可合并。
    _debounce.Interval = TimeSpan.FromMilliseconds(Search.Text.Length == 0 ? 1 : 85);
    _debounce.Start();
    UpdateCommands();
  }

  private void KindChanged(object sender, RoutedEventArgs e)
  {
    if (_resetting || sender is not RadioButton tab || !Enum.TryParse((string)tab.Tag, out ClipFilter kind)) return;
    _kind = kind;
    FocusSearch();
    _ = ReloadAsync();
  }

  private void ResetSearch(object sender, RoutedEventArgs e)
  {
    Search.Clear();
    FocusSearch();
  }

  private void ResetConditions()
  {
    _resetting = true;
    _source = "";
    _since = 0;
    Search.Clear();
    _kind = ClipFilter.All;
    All.IsChecked = true;
    _resetting = false;
    FocusSearch();
    _ = ReloadAsync();
  }

  private bool KeepOrder => _interacted || _menu?.IsOpen == true || _chosen.Count != 0 || IsSending ||
    _editing || !InHistory || _selectedAtPress != 0 || History.IsMouseOver || _loading || _debounce.IsEnabled;

  private void NewContent()
  {
    if (!IsVisible || _released) return;
    // Never move a row under the pointer, invalidate a batch, or let a fresh capture silently
    // change a keyboard selection. '新记录' is the explicit way to accept a reordered view.
    Refresh.Visibility = Visibility.Visible;
    if (!KeepOrder && !_arrival.IsEnabled) _arrival.Start();
  }

  private async void CheckArrival(object? sender, EventArgs e)
  {
    _arrival.Stop();
    if (IsVisible && !KeepOrder) await ReloadAsync(automatic: true);
  }

  private void RefreshClick(object sender, RoutedEventArgs e)
  {
    FocusSearch();
    _ = ReloadAsync();
  }

  internal async Task ReloadAsync(int selection = 0, bool automatic = false)
  {
    if (_released || !IsVisible) return;
    if (!automatic) CancelSubmission();
    _arrival.Stop();
    _debounce.Stop();
    _query?.Cancel();
    var request = _query = new CancellationTokenSource();
    _loading = !automatic;
    _loadError = false;
    StopHover();
    CancelPress();
    if (!automatic) _interacted = selection > 0;
    Refresh.Visibility = Visibility.Collapsed;
    ActiveFilter.Visibility = _since > 0 || _source != "" ? Visibility.Visible : Visibility.Collapsed;
    if (_since != 0) _since = new DateTimeOffset(DateTime.Today).ToUnixTimeMilliseconds();
    UpdateFilterLabel(DateTime.Now);
    var filter = new ClipQuery { Filter = _kind, Text = Search.Text, Since = _since, Source = _source,
      HidePinned = !Filtered && Prefs.PinsCollapsed };
    UpdateCommands();
    try
    {
      var rows = await PagedHistory.OpenAsync(_session.Data, filter, _chosen, LoadFailed, request.Token);
      if (request != _query || request.IsCancellationRequested || !IsVisible) { rows.Dispose(); return; }
      if (automatic && KeepOrder)
      {
        rows.Dispose();
        Refresh.Visibility = Visibility.Visible;
        return;
      }
      Word = filter.Text;
      _loading = false;
      var previous = _rows;
      _rows = rows;
      rows.PageReady += HistoryPageReady;
      // WPF's Selector tries to locate the old selection in the replacement list
      // by visiting every index. ID stability comes from our snapshot, not a scan.
      History.SelectedIndex = -1;
      History.ItemsSource = rows;
      previous?.Dispose();
      ShowFoldedPins(rows.HiddenPins);
      Stats.Text = Filtered ? $"找到 {rows.Count:N0} 条" : $"{rows.Count + rows.HiddenPins:N0} 条";
      if (rows.Count != 0)
      {
        Empty.Visibility = Visibility.Collapsed;
        MoveTo(Math.Min(selection, rows.Count - 1), false);
      }
      else UpdateEmpty();
      UpdateCommands();
    }
    catch (OperationCanceledException) { }
    catch (Exception e)
    {
      if (request == _query) LoadFailed(e);
    }
  }

  private void HistoryPageReady()
  {
    UpdateCommands();
    // A placeholder fits on one line. If the user scrolled to the end, loading
    // two-line records can shrink the logical viewport and leave the last rows
    // below it. Re-anchor only while that exact bottom position is still live.
    if (!History.IsVisible || _loading || _rows == null || _rows.Count == 0 ||
        HistoryViewer(History) is not { VerticalOffset: > 0 } viewer ||
        viewer.VerticalOffset != viewer.ScrollableHeight) return;
    History.UpdateLayout();
    if (viewer.VerticalOffset < viewer.ScrollableHeight) viewer.ScrollToBottom();
  }

  private void UpdateFilterLabel(DateTime now)
  {
    FilterLabel.Text = string.Join("  ·  ", new[] { _since > 0 ? PagedHistory.DayLabel(_since, now) : "",
      ClipRow.SourceLabel(_source) }.Where(x => x != ""));
    System.Windows.Automation.AutomationProperties.SetName(ActiveFilter, "清除筛选，" + FilterLabel.Text);
  }

  private void RefreshClock()
  {
    if (_released || !IsVisible || !InHistory || _rows == null) return;
    var now = DateTime.Now;
    _rows.RefreshTimes(now);
    if (_since > 0) UpdateFilterLabel(now);
  }

  private void LoadFailed(Exception error)
  {
    _loading = false;
    _session.Files.Log("history.read", error);
    _loadError = true;
    ShowFoldedPins(0);
    Stats.Text = "";
    History.SelectedIndex = -1;
    History.ItemsSource = null;
    _rows?.Dispose();
    _rows = null;
    UpdateEmpty();
    UpdateCommands();
  }

  private void UpdateEmpty()
  {
    bool paused = Prefs.IsPaused;
    bool first = !_loadError && !Filtered && !paused;
    Empty.Visibility = Visibility.Visible;
    EmptyLogo.Visibility = first ? Visibility.Visible : Visibility.Collapsed;
    EmptyIcon.Visibility = first ? Visibility.Collapsed : Visibility.Visible;
    EmptyIcon.Kind = _loadError ? "Warning" : Filtered ? "Search" : "PauseCircle";
    EmptyLabel.Text = _loadError ? "暂时无法读取记录" : Filtered ? "没有匹配的记录" :
      paused ? "已暂停记录" : "复制的内容会出现在这里";
    EmptyHint.Text = _loadError ? "请检查磁盘空间或数据目录权限" :
      Filtered ? "试试更短的关键词，或清除筛选条件" :
      paused ? "继续记录后，新的内容将保存在本机" :
      _session.HotKey.Current == null && _session.ShortcutError != null ? "请先在设置中更换快捷键，或从托盘打开" :
      $"复制文字或图片，按 {_session.HotKey.Current ?? Prefs.Shortcut} 在鼠标旁唤起\n选择一条，贴回原输入框";
    EmptyAction.Content = _loadError ? "重试" : Filtered ? "清除条件" : "继续记录";
    EmptyAction.Visibility = first ? Visibility.Collapsed : Visibility.Visible;
    if (_rows?.HiddenPins > 0 && !_loadError)
    {
      EmptyLabel.Text = "置顶记录已收起";
      EmptyHint.Text = "展开上方的置顶记录，或直接搜索";
      EmptyAction.Visibility = Visibility.Collapsed;
    }
  }

  private void EmptyClick(object sender, RoutedEventArgs e)
  {
    if (_loadError) _ = ReloadAsync();
    else if (Filtered) ResetConditions();
    else if (Prefs.IsPaused) _ = _session.PauseAsync(0);
  }

  private void SelectionChanged(object sender, SelectionChangedEventArgs e)
  {
    _rows?.KeepSelection(History.SelectedIndex);
    if (!_resetting && History.SelectedIndex > 0) _interacted = true;
    UpdateCommands();
  }

  private void HistoryScrolled(object sender, ScrollChangedEventArgs e)
  {
    if (e.VerticalChange != 0) StopHover();
    if (e.VerticalOffset > 0 && e.VerticalChange != 0) _interacted = true;
    BackToTop.Visibility = e.VerticalOffset > 0 ? Visibility.Visible : Visibility.Collapsed;
  }

  private void TopClicked(object sender, RoutedEventArgs e)
  {
    MoveTo(0);
    FocusSearch();
  }

  private void SourceClicked(object sender, RoutedEventArgs e)
  {
    if (_loading || IsSending || _editing ||
        sender is not Button { DataContext: ClipRow { Item: { } item, HasSource: true } }) return;
    _ = ApplyFilter(_since, string.Equals(_source, item.Source, StringComparison.OrdinalIgnoreCase) ? "" : item.Source);
  }

  private void UpdateCommands()
  {
    if (Commit == null) return;
    UpdateTarget();
    bool ready = Selection?.Ready == true && !IsSending;
    Commit.IsEnabled = CopyButton.IsEnabled = PreviewButton.IsEnabled = ready;
    BatchBar.Visibility = _chosen.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
    DefaultBar.Visibility = _chosen.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    BatchLabel.Text = $"已选 {_chosen.Count} 条 · 按选择顺序";
  }

  private void MoveTo(int index, bool interacted = true)
  {
    if (_rows == null || _loading || _rows.Count == 0) return;
    if (interacted)
    {
      CancelSubmission();
      _interacted = true;
    }
    int next = Math.Max(0, Math.Min(_rows.Count - 1, index));
    History.SelectedIndex = next;
    if (next == 0) HistoryViewer(History)?.ScrollToTop();
    History.ScrollIntoView(_rows[next]);
    UpdateCommands();
  }

  private static ScrollViewer? HistoryViewer(DependencyObject root)
  {
    for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
    {
      var child = VisualTreeHelper.GetChild(root, i);
      if (child is ScrollViewer viewer) return viewer;
      if (HistoryViewer(child) is ScrollViewer nested) return nested;
    }
    return null;
  }

  private async void ShowFilters(object sender, RoutedEventArgs e)
  {
    int generation = _generation;
    try
    {
      var sources = await _session.Data.Run(store => store.GetSources());
      if (generation != _generation || !InHistory || !IsVisible) return;
      var menu = CreateMenu(MoreFilters);
      AddAction(menu, "所有时间", _since == 0 ? "Checkmark" : "Clock", () => ApplyFilter(0, _source));
      AddAction(menu, "只看今天", _since != 0 ? "Checkmark" : "Calendar",
        () => ApplyFilter(new DateTimeOffset(DateTime.Today).ToUnixTimeMilliseconds(), _source));
      menu.Items.Add(new Separator());
      AddAction(menu, "全部来源", _source == "" ? "Checkmark" : "Apps", () => ApplyFilter(_since, ""));
      foreach (string name in sources.Where(x => x.Length > 0))
      {
        AddAction(menu, ClipRow.SourceLabel(name), string.Equals(_source, name, StringComparison.OrdinalIgnoreCase) ? "Checkmark" : "Window",
          () => ApplyFilter(_since, name));
      }
      menu.IsOpen = true;
    }
    catch (Exception error) { Fail("filter", error); }
  }

  private Task ApplyFilter(long since, string source)
  {
    _since = since;
    _source = source;
    FocusSearch();
    return ReloadAsync();
  }

  private void ClearFilters(object sender, RoutedEventArgs e) => _ = ApplyFilter(0, "");
}
