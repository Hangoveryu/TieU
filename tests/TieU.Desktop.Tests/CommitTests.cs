using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Services;
using TieU.Input;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  // Program.Main has verified our private window station. A regression must
  // never put the synthetic sample on the interactive desktop.
  private static async Task CommitTests(MainWindow panel, HistorySession session)
  {
    await Click(panel.Fix);
    var image = panel.History.Items.Cast<ClipRow>().First(it => it.IsImage);
    long id = image.Item!.Id;
    uint original = ClipboardWriter.CurrentSequence;
    foreach (string step in new[] { "back", "search", "expiry", "cancel-delayed", "hide" })
    {
      panel.History.SelectedIndex = image.Index;
      if (step == "back")
      {
        await Click(panel.PreviewButton);
        await Until(() => panel.Preview.Picture.Source != null, "preview before sending");
      }
      using var stall = new ManualResetEventSlim();
      var blocked = session.Data.Execute(_ =>
      {
        if (!stall.Wait(6000)) throw new TimeoutException("synthetic queue");
      });
      Task request;
      bool completed;
      try
      {
        request = panel.CommitAsync(id, copyOnly: true);
        Check(!request.IsCompleted, "load actually queued " + step);
        if (step == "back") KeyPress(panel, Key.Escape);
        if (step == "search") panel.Search.Text = "设计";
        if (step == "cancel-delayed")
        {
          panel.Notify("保留当前提示");
          panel.CancelSubmission();
          // Force the cancelled read's UI continuation past the request deadline.
          Thread.Sleep(1550);
        }
        if (step == "hide") panel.Conceal();
        completed = await Task.WhenAny(request, Task.Delay(step == "expiry" ? 2600 : 650)) == request;
      }
      finally { stall.Set(); }
      await blocked;
      await request;
      Check(original == ClipboardWriter.CurrentSequence, "cancelled request changed clipboard " + step);
      Check(completed, "release controls without waiting on disk " + step);
      if (step == "expiry") Check(panel.ToastLabel.Text.Contains("超时"), "show timeout on a visible panel");
      if (step == "cancel-delayed")
        Check(panel.ToastLabel.Text == "保留当前提示", "late cancellation must not report timeout");
      if (step == "hide") await panel.OpenAsync(false);
      panel.Search.Clear();
      await panel.ReloadAsync();
      await Dispatcher.Yield(DispatcherPriority.ContextIdle);
      Check(panel.History.IsVisible && panel.Commit.IsEnabled, "can use list after " + step);
    }
    var selected = (ClipRow)panel.History.SelectedItem;
    await panel.CommitAsync(selected.Item!.Id, copyOnly: true);
    Check(original != ClipboardWriter.CurrentSequence && panel.Commit.IsEnabled, "fresh request still works");
    await CheckPasteFeedback(session);
    await Click(panel.Fix);
    Log.WriteLine("PASS disk stall, preview escape, search, timeout, hidden window and deliberate retry");
  }

  private static async Task CheckPasteFeedback(HistorySession session)
  {
    // Leave the main test window in front. The second panel has already handed
    // focus back. Collect callbacks instead of creating a shell notification.
    var tray = new List<string>();
    var other = new MainWindow(session, tray.Add) { ShowActivated = false };
    try
    {
      foreach (var (outcome, reason) in new[]
      {
        (PasteOutcome.ClipboardBusy, "占用"), (PasteOutcome.ClipboardChanged, "新内容"),
        (PasteOutcome.TargetChanged, "原窗口"), (PasteOutcome.Unconfirmed, "不确定"),
        (PasteOutcome.ModifiersHeld, "组合键"), (PasteOutcome.TimedOut, "超时")
      })
      {
        other.Show();
        Check(other.IsVisible && !other.IsActive, "inactive panel before feedback");
        other.FinishCommit(outcome, windowOnly: true, expired: outcome == PasteOutcome.Unconfirmed);
        Check(tray.Count == 1 && tray[0].Contains(reason) && !tray[0].Contains("图片") &&
          !other.IsVisible, "notify once on handoff failure " + outcome);
        tray.Clear();
      }
      other.Show();
      other.FinishCommit(PasteOutcome.Sent, windowOnly: false, expired: true);
      other.Show();
      other.FinishCommit(null, windowOnly: false, expired: false);
      Check(tray.Count == 0, "success and copy-only never trigger tray");
      other.Show();
      await Click(other.Fix);
      other.FinishCommit(PasteOutcome.ClipboardBusy, windowOnly: false, expired: false);
      Check(tray.Count == 0 && other.Toast.IsVisible && other.ToastLabel.Text.Contains("占用"),
        "pinned panel displays its own failure");
    }
    finally
    {
      other.Release();
      other.Close();
    }
    Log.WriteLine("PASS panel and tray paste feedback, timeout and explicit cancellation");
  }
}
