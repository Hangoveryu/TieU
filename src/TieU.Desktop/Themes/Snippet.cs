using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace TieU.Desktop.Themes;

public sealed class Snippet : TextBlock
{
  public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(string),
    typeof(Snippet), new PropertyMetadata("", Rebuild));
  public static readonly DependencyProperty TermProperty = DependencyProperty.Register(nameof(Term), typeof(string),
    typeof(Snippet), new PropertyMetadata("", Rebuild));
  public string Value { get => (string)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
  public string Term { get => (string)GetValue(TermProperty); set => SetValue(TermProperty, value); }

  private static void Rebuild(DependencyObject origin, DependencyPropertyChangedEventArgs e)
  {
    var block = (Snippet)origin;
    string value = block.Value ?? "", term = block.Term ?? "";
    block.Inlines.Clear();
    int at = term.Length == 0 ? -1 : value.IndexOf(term, StringComparison.OrdinalIgnoreCase);
    if (at < 0) { block.Text = value; return; }
    block.Inlines.Add(value.Substring(0, at));
    var match = new Run(value.Substring(at, term.Length));
    match.SetResourceReference(BackgroundProperty, "Highlight");
    match.SetResourceReference(ForegroundProperty, "MatchInk");
    block.Inlines.Add(match);
    block.Inlines.Add(value.Substring(at + term.Length));
  }
}
