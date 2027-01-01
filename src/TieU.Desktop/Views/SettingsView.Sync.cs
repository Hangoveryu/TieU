using System;
using System.Windows;
using TieU.Desktop.Services;
using TieU.Desktop.Sync;

namespace TieU.Desktop.Views;

public partial class SettingsView
{
  private string[] _addresses = Array.Empty<string>();
  private int _address;
  private bool _syncBusy;

  private void SyncVisibility(object sender, DependencyPropertyChangedEventArgs args)
  {
    if (_session == null) return;
    if (SyncPage.IsVisible)
    {
      LoadAddresses();
      RefreshPhone();
    }
    else
    {
      PhoneQr.Source = null;
      HideInvitation();
      SharePrevious.IsChecked = false;
      _session.Phone.Cancel();
    }
  }

  private void LoadAddresses()
  {
    _address = 0;
    try { _addresses = LanSync.Addresses(); }
    catch (Exception error)
    {
      _addresses = Array.Empty<string>();
      _session.Files.Log("phone.address", error);
    }
  }

  private void CycleAddress(object sender, RoutedEventArgs e)
  {
    if (_addresses.Length < 2) LoadAddresses();
    else _address = (_address + 1) % _addresses.Length;
    RefreshPhone();
  }

  private void RefreshPhone()
  {
    if (!SyncPage.IsVisible) return;
    var phone = _session.Phone;
    string? code = phone.Code;
    bool configured = phone.Paired || phone.Invalid;
    bool hasAddress = _addresses.Length > 0;
    SyncStatus.Text = phone.Status;
    SyncDevice.Visibility = configured ? Visibility.Visible : Visibility.Collapsed;
    SyncStart.Visibility = !configured && code == null ? Visibility.Visible : Visibility.Collapsed;
    SyncInvite.Visibility = code != null ? Visibility.Visible : Visibility.Collapsed;
    SyncPrivacy.Visibility = code == null ? Visibility.Visible : Visibility.Collapsed;
    SyncPrivacy.Text = (!Prefs.RememberSource && (!Prefs.ProtectSecrets || !string.IsNullOrWhiteSpace(Prefs.Excluded))
      ? "无法核验来源，电脑新复制的内容仅保存在本机。可在隐私设置中开启记录来源。\n" : "")
      + "仅在可信局域网使用。同步验证码可在手机端开启。敏感内容可能漏检，处理前请在两端分别暂停。";
    PhoneQr.Source = code == null ? null : OfflineQr.Create(code);
    if (code == null) HideInvitation();
    SyncHint.Text = code != null
      ? "用贴友手机版扫码。仅限一台手机，2 分钟内有效，请勿分享。"
      : configured ? "两端通过局域网加密传输文本和链接。删除、置顶只影响本机。"
      : "在同一局域网内，用贴友安卓版扫码。手机可手动发送文字，后台自动读取需授权 Shizuku，部分机型可能延迟。";
    LocalAddress.Text = hasAddress ? "本机   " + _addresses[_address] : "未找到局域网地址";
    NextAddress.Visibility = _addresses.Length == 1 ? Visibility.Collapsed : Visibility.Visible;
    NextAddress.Content = hasAddress ? "切换地址" : "重新检测";
    PhoneInvite.IsEnabled = hasAddress && !_syncBusy && !phone.Blocked;
    PhoneInvite.Content = _syncBusy ? "正在准备…" : "生成配对码";
    SharePrevious.IsEnabled = NextAddress.IsEnabled = !_syncBusy;
    PhoneSwitch.Content = phone.Enabled ? "暂停同步" : "继续同步";
    PhoneSwitch.IsEnabled = phone.Paired && !_syncBusy && !phone.Blocked;
    PhoneLive.IsChecked = phone.Replace;
    PhoneReceipt.Text = phone.Receipt ?? "";
    PhoneReceipt.Visibility = PhoneReceipt.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    PhoneLive.IsEnabled = PhoneHistory.IsEnabled = phone.Enabled && !_syncBusy && !phone.Blocked;
    PhoneForget.IsEnabled = !_syncBusy;
    RefreshWeek(phone);
    long at = phone.Last;
    PhoneLast.Text = at == 0 ? phone.Address ?? "无法验证本机凭据"
      : "最近同步   " + DateTimeOffset.FromUnixTimeMilliseconds(at).LocalDateTime.ToString("MM-dd HH:mm");
  }

  private void RefreshWeek(LanSync phone)
  {
    var week = phone.Week;
    int[]? report = week.Snapshot();
    WeekAction.IsEnabled = !_syncBusy && (phone.Paired || week.HasRecord);
    WeekAction.Content = week.HasRecord ? "停止并清空诊断…" : "开始 7 天诊断…";
    WeekInfo.Visibility = week.HasRecord ? Visibility.Visible : Visibility.Collapsed;
    if (week.Failed) { WeekInfo.Text = "诊断文件不可用。请检查存储空间或清空重试。"; return; }
    if (report == null) return;
    const int size = WeekDiagnostics.Size;
    bool mobile = report.Length == 2 * size;
    int Total(int offset, int field)
    {
      int sum = 0;
      for (int i = 0; i < 7; i++)
        sum += Math.Min(int.MaxValue - sum, report[offset + 2 + i * WeekDiagnostics.Fields + field]);
      return sum;
    }
    bool complete = report[1] >= WeekDiagnostics.Minutes;
    if (complete) WeekAction.Content = "清空诊断…";
    string state = complete ? "已结束" : $"第 {report[1] / 1440 + 1} 天";
    long written = (long)Total(0, (int)WeekEvent.Written) + Total(0, (int)WeekEvent.Resumed);
    string detail = "未收到手机汇总。请在手机「运行统计」中开启 7 天诊断。";
    if (mobile)
    {
      string until = DateTimeOffset.FromUnixTimeSeconds(60L * (report[size] + report[size + 1]))
        .LocalDateTime.ToString("MM-dd HH:mm");
      detail = $"手机写入 {(long)Total(size, 9) + Total(size, 10)} 次 · 读取中断 {Total(size, 5)} 次\n手机汇总截至 {until}";
    }
    WeekInfo.Text = $"7 天诊断 · {state}　电脑写入 {written} 次\n{detail}";
  }

  private void ToggleWeek(object sender, RoutedEventArgs e)
  {
    var week = _session.Phone.Week;
    if (week.HasRecord)
    {
      if (!Confirm("清空电脑上的诊断？", "停止本次诊断并删除电脑上的双端汇总。手机上的诊断仍会保留。如需重新开始，请先清空两端，再分别开启。配对与历史不受影响。")) return;
      if (!week.Clear()) _panel.Notify("诊断文件未能删除，请重试");
    }
    else
    {
      if (!_session.Phone.Paired || !Confirm("开始 7 天诊断？", "每天只汇总连接、收发和剪贴板写入的次数与耗时，不保存内容、来源或设备标识。7 天后停止记录，本机保留报告，清空或解绑时删除。\n\n要包含手机数据，请在手机「同步设置 → 运行统计」也开启 7 天诊断。")) return;
      if (_session.Phone.Paired && !week.Start()) _panel.Notify("诊断未能开启，请检查数据目录");
    }
    RefreshPhone();
  }

  private async void CreateInvite(object sender, RoutedEventArgs e)
  {
    if (_syncBusy || _addresses.Length == 0) return;
    _syncBusy = true;
    RefreshPhone();
    try { await _session.Phone.InviteAsync(_addresses[_address], SharePrevious.IsChecked == true); }
    catch (Exception ex)
    {
      LoadAddresses();
      _panel.Fail("phone.invite", ex, "无法生成配对码，请检查本机网络");
    }
    finally { _syncBusy = false; RefreshPhone(); }
  }

  private void CancelPairing(object sender, RoutedEventArgs e) => _session.Phone.Cancel();

  private void HideInvitation()
  {
    ManualInvitation.Text = "";
    ManualInvitation.Visibility = Visibility.Collapsed;
    ShowInvitation.Content = "无法扫码？";
  }

  private void ToggleInvitation(object sender, RoutedEventArgs e)
  {
    if (ManualInvitation.IsVisible || _session.Phone.Code == null) { HideInvitation(); return; }
    ManualInvitation.Text = _session.Phone.Code;
    ManualInvitation.Visibility = Visibility.Visible;
    ShowInvitation.Content = "隐藏配对串";
    ManualInvitation.BringIntoView();
  }

  private void ToggleSync(object sender, RoutedEventArgs e) =>
    ConfigurePhone(!_session.Phone.Enabled, _session.Phone.Replace);

  private void ToggleLive(object sender, RoutedEventArgs e) =>
    ConfigurePhone(_session.Phone.Enabled, PhoneLive.IsChecked == true);

  private void ConfigurePhone(bool enabled, bool replace)
  {
    try { _session.Phone.Configure(enabled, replace); }
    catch (Exception ex) { _panel.Fail("phone.configure", ex, "设置未保存，请检查数据目录"); }
    RefreshPhone();
  }

  private async void ForgetPhone(object sender, RoutedEventArgs e)
  {
    if (_syncBusy || !Confirm("解除手机配对", "停止连接并清除本机配对凭据。两端已保存的历史仍会保留。确认解除吗？")) return;
    _syncBusy = true;
    RefreshPhone();
    try
    {
      await _session.Phone.ForgetAsync();
      SharePrevious.IsChecked = false;
      LoadAddresses();
    }
    catch (Exception ex) { _panel.Fail("phone.forget", ex, "清除配对失败，请重试"); }
    finally { _syncBusy = false; RefreshPhone(); }
  }

  private async void ShareHistory(object sender, RoutedEventArgs e)
  {
    if (_syncBusy || !Confirm("发送电脑历史", "将最近最多 500 条符合条件的文本和链接加入发送队列。已有记录可能含敏感内容，手机会保留副本。继续吗？")) return;
    _syncBusy = true;
    RefreshPhone();
    try
    {
      int count = await _session.Phone.IncludeHistoryAsync();
      _panel.Notify(count == 0 ? "没有可发送的记录" : $"已加入发送队列   {count} 条");
    }
    catch (Exception ex) { _panel.Fail("phone.history", ex, "未能加入发送队列"); }
    finally { _syncBusy = false; RefreshPhone(); }
  }
}
