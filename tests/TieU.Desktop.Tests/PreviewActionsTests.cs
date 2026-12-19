using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using TieU.Capture;
using TieU.Desktop.Views;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  private static async Task CheckPreviewActions(MainWindow panel)
  {
    var view = panel.Preview;
    var editor = view.Editor;
    async Task Choose(Button button, string label)
    {
      await Click(button);
      var menu = panel.CurrentMenu ?? throw new InvalidOperationException("Missing menu " + label);
      Check(menu.IsOpen && menu.PlacementTarget == button, "menu anchored " + label);
      var item = menu.Items.OfType<MenuItem>().Single(i => i.Header as string == label);
      menu.IsOpen = false;
      item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
      await Dispatcher.Yield(DispatcherPriority.ContextIdle);
    }

    Check(PreviewText.RemoveBlankLines("   \r\n A \n\t\n B\r\n") == " A \n B", "blank rows and indent");
    Check(PreviewText.DistinctLines("a\r\nA\ra\nA") == "a\r\nA", "stable ordinal distinct rows");
    Check(PreviewText.JoinLines(" 甲\r\n \n乙   丙  ") == "甲 乙   丙", "join keeps internal spaces");
    Check(PreviewText.JoinLines(new string('\n', ClipboardMonitor.MaxTextLength)) == "", "bounded blank rows");

    var parts = editor.Text.Split(new[] { Environment.NewLine }, StringSplitOptions.None);
    Check(parts.Length == 2 && view.MergeOptions.IsEnabled && view.MergeOptions.IsVisible &&
      view.SeparatorLabel.Text == "换行", "merge uses original selection");
    await Click(view.Reverse);
    Check(editor.Text == parts[1] + Environment.NewLine + parts[0], "reverse merge");
    await Choose(view.SeparatorChoice, "制表符");
    Check(editor.Text == parts[1] + "\t" + parts[0], "spreadsheet separator");
    await Choose(view.SeparatorChoice, "不分隔");
    Check(editor.Text == parts[1] + parts[0], "empty separator");

    view.OpenMerged(new[] { "会议纪要\r\n周五前确认", "排期表", "参考资料" });
    await Choose(view.SeparatorChoice, "顿号");
    await Click(view.Reverse);
    string joined = "参考资料、排期表、会议纪要\r\n周五前确认";
    Check(editor.Text == joined, "reverse preserves line breaks inside entries");
    editor.Select(5, 3);
    await Snap(panel, "merge-selection");
    Check(view.Default.Content as string == "复制选区" && view.FormatLabel.Text == "处理选区",
      "selection command and formatting scope");
    double width = panel.Width, height = panel.Height;
    panel.Width = panel.MinWidth;
    panel.Height = panel.MinHeight;
    await Snap(panel, "merge-options-compact");
    Check(view.Details.ActualWidth > 72 && view.Stats.ActualWidth > 120, "compact preview room");
    panel.Width = width;
    panel.Height = height;
    editor.Text = "开始  A\r\n A\r\n B  结束";
    Check(!view.Reverse.IsEnabled && !view.SeparatorChoice.IsEnabled && view.Revert.IsEnabled,
      "edited text protected from recomposition");
    editor.Select(2, editor.Text.Length - 4);
    await Choose(view.FormatButton, "合为一行");
    Check(editor.SelectedText == "A A B" && editor.Text == "开始A A B结束", "selection-only transformation");
    await Click(view.Revert);
    Check(editor.Text == joined && view.Reverse.IsEnabled && !view.Revert.IsEnabled, "reset selected format");
    editor.Text = "  文本 \r\n \r\n A\r\n A\r\nB  ";
    await Choose(view.FormatButton, "去除首尾空白");
    await Choose(view.FormatButton, "移除空行");
    await Choose(view.FormatButton, "按行去重");
    Check(editor.Text == "文本 \r\n A\r\nB" && editor.SelectionLength == 0, "chained text actions");
    await Click(view.Revert);
    Check(editor.Text == joined, "edits never modify original parts");
  }

  private static async Task CheckSelectionCopy(MainWindow panel)
  {
    var view = panel.Preview;
    var editor = view.Editor;
    await Until(() => !panel.IsSending, "previous copy complete");
    Check(!view.MergeOptions.IsVisible, "release merge options");
    editor.Select(2, 2);
    uint before = ClipboardWriter.CurrentSequence;
    await Click(view.Default);
    await Until(() => !panel.IsSending && ClipboardWriter.CurrentSequence != before, "selected copy");
    Check(Clipboard.GetText() == "编辑", "copy only the selected range");
    editor.Select(5, 2);
    before = ClipboardWriter.CurrentSequence;
    ApplicationCommands.Copy.Execute(null, editor);
    await Until(() => !panel.IsSending && ClipboardWriter.CurrentSequence != before, "editor copy command");
    Check(Clipboard.GetText() == "模拟", "keyboard selection copy");
    editor.Select(0, 0);
    Check(view.Default.Content as string == "复制", "clear selection restores action");
  }
}
