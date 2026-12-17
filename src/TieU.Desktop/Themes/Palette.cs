using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;

namespace TieU.Desktop.Themes;

internal static class Palette
{
  private static readonly (string Key, string Day, string Night, Func<Brush> Contrast)[] Colors =
  {
    ("Paper", "#FFFFFF", "#1A1E25", () => SystemColors.WindowBrush),
    ("Chrome", "#F1F6FD", "#202731", () => SystemColors.WindowBrush),
    ("Subtle", "#F6F8FB", "#212731", () => SystemColors.ControlBrush),
    ("Field", "#FFFFFF", "#161B22", () => SystemColors.WindowBrush),
    ("FieldStroke", "#CBD8E8", "#414C5B", () => SystemColors.WindowTextBrush),
    ("RowHighlight", "#88B5ED", "#537EBA", () => SystemColors.HighlightBrush),
    ("Stroke", "#DFE6EE", "#313A46", () => SystemColors.WindowTextBrush),
    ("Frame", "#B6C5D9", "#485566", () => SystemColors.WindowTextBrush),
    ("Ink", "#142238", "#EFF4F9", () => SystemColors.WindowTextBrush),
    ("Secondary", "#526378", "#B4C0CF", () => SystemColors.WindowTextBrush),
    ("Muted", "#63748A", "#9EABBD", () => SystemColors.WindowTextBrush),
    ("Faint", "#798BA3", "#8998AB", () => SystemColors.GrayTextBrush),
    ("Hover", "#EDF3FB", "#293241", () => SystemColors.ControlBrush),
    ("Pressed", "#D9E8FA", "#344459", () => SystemColors.ControlBrush),
    ("Accent", "#1265D8", "#83B6FF", () => SystemColors.HotTrackBrush),
    ("AccentInk", "#0759C6", "#9DC6FF", () => SystemColors.HotTrackBrush),
    ("Selection", "#E7F1FF", "#233B5A", () => SystemColors.HighlightBrush),
    ("SelectionInk", "#0F2A4D", "#F2F7FF", () => SystemColors.HighlightTextBrush),
    ("Highlight", "#FFE4A0", "#684D1E", () => SystemColors.HighlightBrush),
    ("SelectedMeta", "#445F81", "#B9D3F6", () => SystemColors.HighlightTextBrush),
    ("Mark", "#DB8B00", "#FFC143", () => SystemColors.HotTrackBrush),
    ("Note", "#FFF6DA", "#3D3322", () => SystemColors.WindowBrush),
    ("NoteText", "#8B5404", "#FFD37B", () => SystemColors.WindowTextBrush),
    ("Danger", "#B52C32", "#FF989B", () => SystemColors.WindowTextBrush),
    ("DangerFill", "#C13739", "#AD2B32", () => SystemColors.HighlightBrush),
    ("Primary", "#0F62D6", "#1564D1", () => SystemColors.HighlightBrush),
    ("WhiteInk", "#FFFFFF", "#FFFFFF", () => SystemColors.HighlightTextBrush),
    ("Toast", "#182C47", "#DCE9FC", () => SystemColors.WindowBrush),
    ("ToastInk", "#FFFFFF", "#142238", () => SystemColors.WindowTextBrush),
    ("Thumb", "#BFCBDB", "#48566A", () => SystemColors.GrayTextBrush)
  };

  public static bool Dark { get; private set; }
  private static string? _current;

  public static void Apply(string mode)
  {
    bool high = SystemParameters.HighContrast;
    bool dark = mode == "dark" || (mode == "system" && SystemDark());
    string variant = high ? "contrast" : dark ? "dark" : "light";
    if (_current == variant && !high) return;
    Dark = dark;
    _current = variant;
    var resources = Application.Current.Resources;
    foreach (var entry in Colors)
    {
      if (high) resources[entry.Key] = entry.Contrast();
      else
      {
        var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(dark ? entry.Night : entry.Day));
        brush.Freeze();
        resources[entry.Key] = brush;
      }
    }
  }

  private static bool SystemDark()
  {
    try
    {
      using var personal = Registry.CurrentUser.OpenSubKey(
        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
      return personal?.GetValue("AppsUseLightTheme") is int value && value == 0;
    }
    catch (Exception) { return false; }
  }
}
