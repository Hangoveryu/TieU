using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TieU.Desktop.Themes;

/// <summary>Fluent 20px paths retain their designed view box, padding and stroke weights.</summary>
public sealed class Glyph : Control
{
  public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
    nameof(Kind), typeof(string), typeof(Glyph), new FrameworkPropertyMetadata("", FrameworkPropertyMetadataOptions.AffectsRender));

  static Glyph()
  {
    ForegroundProperty.OverrideMetadata(typeof(Glyph), new FrameworkPropertyMetadata(null,
      FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));
    FocusableProperty.OverrideMetadata(typeof(Glyph), new FrameworkPropertyMetadata(false));
  }

  public string Kind { get => (string)GetValue(KindProperty); set => SetValue(KindProperty, value); }

  protected override Size MeasureOverride(Size constraint) =>
    new(Math.Min(20, constraint.Width), Math.Min(20, constraint.Height));

  protected override void OnRender(DrawingContext context)
  {
    if (string.IsNullOrEmpty(Kind) || TryFindResource("Glyph." + Kind) is not Geometry icon) return;
    double s = Math.Min(ActualWidth, ActualHeight) / 20;
    if (s <= 0) return;
    var offset = new Point((ActualWidth - 20 * s) / 2, (ActualHeight - 20 * s) / 2);
    bool transform = s != 1 || offset.X != 0 || offset.Y != 0;
    if (transform) context.PushTransform(new MatrixTransform(s, 0, 0, s, offset.X, offset.Y));
    context.DrawGeometry(Foreground, null, icon);
    if (transform) context.Pop();
  }
}
