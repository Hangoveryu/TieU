using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using TieU.Desktop.History;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  private static void VerifyRows(MainWindow panel)
  {
    // The first four fixture records include the selected pin, ordinary text, a link and a picture.
    double previousBottom = 0;
    for (int i = 0; i < 4; i++)
    {
      var row = VisibleRow(panel.History.ItemContainerGenerator.ContainerFromIndex(i));
      var clip = (ClipRow)row.DataContext;
      Check(clip.Ready && (i != 3 || clip.IsImage), "visible row fixture");
      Check(row.CornerRadius.TopLeft > 0 && row.BorderThickness == new Thickness(1), "rounded record border");
      string color = i == panel.History.SelectedIndex || row.IsMouseOver ? "RowHighlight" : "FieldStroke";
      Check(row.BorderBrush == (Brush)row.FindResource(color), "record border state");
      double top = row.TranslatePoint(new Point(), panel.History).Y;
      Check(i == 0 || top > previousBottom, "adjacent record borders are spaced apart");
      previousBottom = top + row.ActualHeight;
    }
  }
}
