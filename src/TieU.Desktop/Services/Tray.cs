using System;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace TieU.Desktop.Services;

internal sealed class Tray : IDisposable
{
  private readonly NotifyIcon _icon;
  private readonly ContextMenuStrip _menu;
  private readonly Icon _brand;
  private readonly ToolStripMenuItem _pause;
  private readonly ToolStripMenuItem _open;
  private readonly HistorySession _session;
  private readonly Timer _timer = new() { Interval = 140 };
  private readonly Action _toggle;

  public Tray(HistorySession session, Action toggle, Action settings, Action exit)
  {
    _session = session;
    _toggle = toggle;
    _brand = LoadIcon();
    _menu = new ContextMenuStrip { ShowImageMargin = false, ShowCheckMargin = false };
    _open = new ToolStripMenuItem("显示贴友", null, (_, _) => toggle());
    _pause = new ToolStripMenuItem("暂停记录", null, async (_, _) =>
      await session.PauseAsync(session.Preferences.IsPaused ? 0 : long.MaxValue));
    _menu.Items.Add(_open);
    _menu.Items.Add(new ToolStripSeparator());
    _menu.Items.Add(_pause);
    _menu.Items.Add("暂停 15 分钟", null, async (_, _) =>
      await session.PauseAsync(DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeMilliseconds()));
    _menu.Items.Add("设置", null, (_, _) => settings());
    _menu.Items.Add(new ToolStripSeparator());
    _menu.Items.Add("退出贴友", null, (_, _) => exit());
    _icon = new NotifyIcon { Icon = _brand, ContextMenuStrip = _menu, Text = "贴友", Visible = true };
    _icon.MouseUp += MouseUp;
    _timer.Tick += (_, _) => { _timer.Stop(); _toggle(); };
    _session.OptionsChanged += Update;
    Update();
  }

  private void MouseUp(object? sender, MouseEventArgs e)
  {
    _timer.Stop();
    if (e.Button == MouseButtons.Left) _timer.Start();
  }

  public void Update()
  {
    bool paused = _session.Preferences.IsPaused;
    _pause.Text = paused ? "继续记录" : "暂停记录";
    string key = _session.HotKey.Current ?? "未设置快捷键";
    _open.ShortcutKeyDisplayString = _session.HotKey.Current ?? "";
    _icon.Text = _session.ListenerError != null ? "贴友 · 记录服务异常" :
      paused ? "贴友 · 已暂停记录" : "贴友 · " + key;
  }

  public void Notify(string text)
  {
    _icon.ShowBalloonTip(3500, "贴友", text, ToolTipIcon.Info);
  }

  [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr handle);

  private static Icon LoadIcon()
  {
    int size = SystemInformation.SmallIconSize.Width > 16 ? 32 : 16;
    var stream = System.Windows.Application.GetResourceStream(
      new Uri("/TieU;component/Assets/Tray" + size + ".png", UriKind.Relative)).Stream;
    using (stream)
    using (var bitmap = new Bitmap(stream))
    {
      IntPtr handle = bitmap.GetHicon();
      try { return (Icon)Icon.FromHandle(handle).Clone(); }
      finally { DestroyIcon(handle); }
    }
  }

  public void Dispose()
  {
    _session.OptionsChanged -= Update;
    _timer.Dispose();
    _icon.Visible = false;
    _icon.Dispose();
    _menu.Dispose();
    _brand.Dispose();
  }
}
