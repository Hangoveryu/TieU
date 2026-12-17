using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.History;
using TieU.Desktop.Services;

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
    foreach (string step in new[] { "back", "search", "expiry", "hide" })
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
        if (step == "hide") panel.Conceal();
        completed = await Task.WhenAny(request, Task.Delay(step == "expiry" ? 2600 : 650)) == request;
      }
      finally { stall.Set(); }
      await blocked;
      await request;
      Check(original == ClipboardWriter.CurrentSequence, "cancelled request changed clipboard " + step);
      Check(completed, "release controls without waiting on disk " + step);
      if (step == "hide") await panel.OpenAsync(false);
      panel.Search.Clear();
      await panel.ReloadAsync();
      await Dispatcher.Yield(DispatcherPriority.ContextIdle);
      Check(panel.History.IsVisible && panel.Commit.IsEnabled, "can use list after " + step);
    }
    var selected = (ClipRow)panel.History.SelectedItem;
    await panel.CommitAsync(selected.Item!.Id, copyOnly: true);
    Check(original != ClipboardWriter.CurrentSequence && panel.Commit.IsEnabled, "fresh request still works");
    await Click(panel.Fix);
    Log.WriteLine("PASS disk stall, preview escape, search, timeout, hidden window and deliberate retry");
  }
}
