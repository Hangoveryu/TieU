using System;
using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using Pair = (int Light, int Dark);

namespace TieU.Desktop.Themes;

internal static class Palette
{
  // Adjacent values are light/dark pairs. Keep the system brushes live for
  // changes between Windows high contrast profiles.
  private static readonly (string Key, Func<Brush> Contrast,
    Pair Sky, Pair Ink, Pair Wheat, Pair Pine, Pair Polar, Pair Peach)[] Colors =
  {
    ("Paper", () => SystemColors.WindowBrush,
      (0xFFFFFF, 0x1A1E25), (0xFCFCFC, 0x181A1D), (0xFFFBF1, 0x28211C),
      (0xF1F8F4, 0x14241F), (0xF6F6FF, 0x16172E), (0xFFF5F7, 0x2D1C28)),
    ("Chrome", () => SystemColors.WindowBrush,
      (0xF1F6FD, 0x202731), (0xF3F4F5, 0x212428), (0xF8ECD3, 0x32291F),
      (0xDCEFE5, 0x193029), (0xE8E7FF, 0x202042), (0xFFE5EC, 0x3D2333)),
    ("Subtle", () => SystemColors.ControlBrush,
      (0xF6F8FB, 0x212731), (0xF7F8F9, 0x1D2023), (0xFBF1DD, 0x30271D),
      (0xE7F3EB, 0x1B2D26), (0xEFEEFF, 0x1C1D37), (0xFFEEF2, 0x36202E)),
    ("Field", () => SystemColors.WindowBrush,
      (0xFFFFFF, 0x161B22), (0xFFFFFF, 0x121416), (0xFFFDF8, 0x211C17),
      (0xFFFFFF, 0x102019), (0xFFFFFF, 0x111229), (0xFFFFFF, 0x251621)),
    ("FieldStroke", () => SystemColors.WindowTextBrush,
      (0xCBD8E8, 0x414C5B), (0xC7CBD0, 0x454A51), (0xDBC8A8, 0x60503E),
      (0xC7DFD3, 0x36564B), (0xD5D3F1, 0x3C4068), (0xF2CBD5, 0x674254)),
    ("RowHighlight", () => SystemColors.HighlightBrush,
      (0x88B5ED, 0x537EBA), (0x7C8998, 0x858D99), (0xC59550, 0xA37B42),
      (0x5EA68B, 0x5DAD91), (0x9785EC, 0x9C87F8), (0xED8DA8, 0xC9789C)),
    ("Stroke", () => SystemColors.WindowTextBrush,
      (0xDFE6EE, 0x313A46), (0xE0E3E7, 0x353A41), (0xE9DCC3, 0x4B3C30),
      (0xD3E6DC, 0x2C473C), (0xE2DFF8, 0x31345B), (0xF8DAE1, 0x553346)),
    ("Frame", () => SystemColors.WindowTextBrush,
      (0xB6C5D9, 0x485566), (0xB7BEC6, 0x484D53), (0xD6BD91, 0x624C35),
      (0xA7C8B8, 0x47695B), (0xB5ADE5, 0x514E85), (0xE8AFBD, 0x815368)),
    ("Ink", () => SystemColors.WindowTextBrush,
      (0x142238, 0xEFF4F9), (0x181D23, 0xF3F4F6), (0x432F20, 0xFCEBD4),
      (0x123E31, 0xE2F7EE), (0x242347, 0xF1EFFF), (0x532B3B, 0xFDEBF3)),
    ("Secondary", () => SystemColors.WindowTextBrush,
      (0x526378, 0xB4C0CF), (0x404852, 0xC7CDD4), (0x6B5034, 0xDCC4A4),
      (0x355F4F, 0xB7D9C9), (0x4D497C, 0xC6C2EB), (0x794458, 0xEBC0D6)),
    ("Muted", () => SystemColors.WindowTextBrush,
      (0x5E6F84, 0x9EABBD), (0x596270, 0xA3ABB5), (0x7B6246, 0xC5AD8D),
      (0x496D5F, 0x9BC0B1), (0x615C88, 0xADAFD4), (0x895467, 0xD1A7BF)),
    ("Faint", () => SystemColors.GrayTextBrush,
      (0x798BA3, 0x8998AB), (0x697481, 0x959DA6), (0x856C4E, 0xB59E7F),
      (0x577568, 0x91B3A7), (0x726D92, 0x9CA3C4), (0x945A70, 0xBF95AA)),
    ("Hover", () => SystemColors.ControlBrush,
      (0xEDF3FB, 0x293241), (0xF2F3F5, 0x282C31), (0xF9EED7, 0x3C3022),
      (0xE6F4EC, 0x223D33), (0xEDEBFF, 0x26264B), (0xFFE9EE, 0x48283A)),
    ("Pressed", () => SystemColors.ControlBrush,
      (0xD9E8FA, 0x344459), (0xDDE1E6, 0x383D44), (0xF3DFBC, 0x564027),
      (0xC6E7D5, 0x325744), (0xDAD4FF, 0x403877), (0xFFD8E1, 0x66334F)),
    ("Accent", () => SystemColors.HotTrackBrush,
      (0x1265D8, 0x83B6FF), (0x344251, 0xE5E9EE), (0x995511, 0xF7BE6C),
      (0x087252, 0x6DDDA9), (0x6045CE, 0xBBA6FF), (0xC12E5C, 0xFF91B1)),
    ("AccentInk", () => SystemColors.HotTrackBrush,
      (0x0759C6, 0x9DC6FF), (0x223344, 0xEEF1F4), (0x86450F, 0xFFD693),
      (0x006345, 0x85E9B7), (0x5436B8, 0xD4C4FF), (0xAE234E, 0xFFA3C0)),
    ("Selection", () => SystemColors.HighlightBrush,
      (0xE7F1FF, 0x233B5A), (0xE5E9EF, 0x393F47), (0xF9E6BC, 0x503A20),
      (0xD2EFDE, 0x234B3D), (0xE5DFFF, 0x383265), (0xFFDCE6, 0x592C43)),
    ("SelectionInk", () => SystemColors.HighlightTextBrush,
      (0x0F2A4D, 0xF2F7FF), (0x121B24, 0xFFFFFF), (0x512A10, 0xFFF0D6),
      (0x103C2E, 0xF0FFF5), (0x291D69, 0xF7F5FF), (0x651833, 0xFFF2F7)),
    ("Highlight", () => SystemColors.HighlightBrush,
      (0xFFE4A0, 0x684D1E), (0xFBE4AA, 0x695325), (0xFFC562, 0x845817),
      (0xFFDA81, 0x756028), (0xFDD7B8, 0x674C8F), (0xFFD089, 0x80482B)),
    ("SelectedMeta", () => SystemColors.HighlightTextBrush,
      (0x445F81, 0xB9D3F6), (0x394754, 0xD0D6DE), (0x715129, 0xEED1A8),
      (0x31614E, 0xB3E7CA), (0x514587, 0xC6C2EC), (0x78354C, 0xF3C9DC)),
    ("Mark", () => SystemColors.HotTrackBrush,
      (0xBF7500, 0xFFC143), (0xA55A12, 0xEBB875), (0xB35314, 0xF89A61),
      (0xAC7010, 0xF6C55F), (0x047C82, 0x5CE3DB), (0xBD5D0D, 0xFFC871)),
    ("Note", () => SystemColors.WindowBrush,
      (0xFFF6DA, 0x3D3322), (0xF6EEDA, 0x403829), (0xF9E6C5, 0x48371F),
      (0xFCF3CE, 0x3C3926), (0xFDF0DE, 0x423246), (0xFFF0D5, 0x553725)),
    ("NoteText", () => SystemColors.WindowTextBrush,
      (0x8B5404, 0xFFD37B), (0x654A17, 0xF8D396), (0x754108, 0xFFCA82),
      (0x7E510B, 0xFDD47E), (0x804012, 0xFFCA92), (0x87461E, 0xFFD28E)),
    ("Danger", () => SystemColors.WindowTextBrush,
      (0xB52C32, 0xFF989B), (0xB53132, 0xFF9A9B), (0xAA3430, 0xFF9B87),
      (0xAB3636, 0xFBA3A0), (0xB12654, 0xFFA6BF), (0xAC2539, 0xFFA48F)),
    ("DangerFill", () => SystemColors.HighlightBrush,
      (0xC13739, 0xAD2B32), (0xAA2528, 0x922F38), (0xAD3224, 0xB03924),
      (0xAB3434, 0x9E3532), (0xAC2251, 0xA32C59), (0xAD273B, 0xAD3539)),
    ("Primary", () => SystemColors.HighlightBrush,
      (0x0F62D6, 0x1564D1), (0x293642, 0xE3E7ED), (0x915016, 0xF6BD67),
      (0x086747, 0x77DBAD), (0x5946CD, 0xC1ADFF), (0xB92755, 0xFF9ABA)),
    ("WhiteInk", () => SystemColors.HighlightTextBrush,
      (0xFFFFFF, 0xFFFFFF), (0xFFFFFF, 0x161A20), (0xFFFDF7, 0x311E0A),
      (0xFFFFFF, 0x0E3023), (0xFFFFFF, 0x211A3D), (0xFFFFFF, 0x42152A)),
    ("Toast", () => SystemColors.WindowBrush,
      (0x182C47, 0xDCE9FC), (0x202A36, 0xE2E6EB), (0x4B311E, 0xFBF0D7),
      (0x153F32, 0xD4F7E7), (0x2C2456, 0xE9E5FF), (0x61233E, 0xFFE7F2)),
    ("ToastInk", () => SystemColors.WindowTextBrush,
      (0xFFFFFF, 0x142238), (0xF5F8FB, 0x181B1E), (0xFFF5EB, 0x342618),
      (0xECFFF5, 0x173C2E), (0xF3F1FF, 0x242044), (0xFFF2F6, 0x502039)),
    ("Thumb", () => SystemColors.GrayTextBrush,
      (0xBFCBDB, 0x48566A), (0xBFC4CB, 0x575F69), (0xD8BF97, 0x785D41),
      (0xB2CFC3, 0x426C59), (0xC2BAEA, 0x575881), (0xEFBACC, 0x84506A)),
  };

  public static bool Dark { get; private set; }
  private static (string Preset, bool Dark, bool High)? _current;

  private static SolidColorBrush Solid(int rgb, byte alpha = 255)
  {
    var brush = new SolidColorBrush(Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
    brush.Freeze();
    return brush;
  }

  public static SolidColorBrush BrushFor(string key, string preset, bool dark)
  {
    foreach (var color in Colors)
    {
      if (color.Key != key) continue;
      Pair pair = preset switch
      {
        "ink" => color.Ink, "wheat" => color.Wheat, "pine" => color.Pine,
        "polar" => color.Polar, "peach" => color.Peach, _ => color.Sky
      };
      return Solid(dark ? pair.Dark : pair.Light);
    }
    throw new ArgumentOutOfRangeException(nameof(key));
  }

  public static void Apply(string mode, string preset = "sky") =>
    ApplyColors(preset, mode == "dark" || (mode == "system" && SystemDark()), SystemParameters.HighContrast);

  internal static void ApplyColors(string preset, bool dark, bool high)
  {
    if (!high && _current == (preset, dark, high)) return;
    Dark = dark;
    var r = Application.Current.Resources;
    foreach (var entry in Colors)
      r[entry.Key] = high ? entry.Contrast() : BrushFor(entry.Key, preset, dark);

    r["ThemeDark"] = dark;
    r["ThemeArtwork"] = high ? Visibility.Hidden : Visibility.Visible;
    r["ContrastNotice"] = high ? Visibility.Visible : Visibility.Collapsed;
    // In high contrast, rely on the system for both the foreground and its
    // paired background. Leave the saved preset untouched for the return.
    SetDetails(r, high ? "sky" : preset, dark, high);
    _current = (preset, dark, high);
  }

  private static void SetDetails(ResourceDictionary r, string preset, bool dark, bool high)
  {
    bool ink = preset == "ink", wheat = preset == "wheat", pine = preset == "pine";
    bool polar = preset == "polar", peach = preset == "peach";
    var accent = ((SolidColorBrush)r["Accent"]).Color;
    int rgb = accent.R << 16 | accent.G << 8 | accent.B;
    r["HoverTint"] = high ? Brushes.Transparent : Solid(rgb, 22);
    r["PressedTint"] = high ? Brushes.Transparent : Solid(rgb, 40);
    r["MatchInk"] = r[high ? "SelectionInk" : "Ink"];
    r["LinkInk"] = polar ? Solid(dark ? 0x68E1DF : 0x036D7A)
      : peach ? Solid(dark ? 0xD4B4FF : 0x6746B0) : r["AccentInk"];
    r["LinkDecoration"] = ink || high ? TextDecorations.Underline : new TextDecorationCollection();

    var ui = (FontFamily)r["UI"];
    r["HeadingFont"] = wheat ? new FontFamily("SimSun, Microsoft YaHei UI") : ui;
    r["HeadingSize"] = wheat ? 13.0 : 12.0;
    r["HeadingInk"] = r[pine || peach ? "AccentInk" : "Secondary"];
    r["MetaFont"] = polar ? new FontFamily("Consolas, Microsoft YaHei UI, Microsoft YaHei") : ui;
    r["PaperRule"] = wheat ? Visibility.Visible : Visibility.Collapsed;
    r["PaperFold"] = wheat ? Visibility.Visible : Visibility.Collapsed;
    r["RowFill"] = r[pine || peach ? "Field" : polar ? "Subtle" : "Paper"];
    r["RowStroke"] = r[preset == "sky" ? "FieldStroke" : "Stroke"];
    r["RowThickness"] = ink ? new Thickness(0, 0, 0, 1) : wheat ? new Thickness(3, 1, 1, 1) : new Thickness(1);
    r["RowRadius"] = new CornerRadius(ink ? 3 : wheat ? 5 : pine ? 12 : polar ? 8 : peach ? 16 : 7);
    r["SelectionBar"] = wheat || peach ? Brushes.Transparent : r[polar ? "LinkInk" : "Accent"];
    r["BarWidth"] = ink ? 5.0 : pine ? 4.0 : polar ? 2.0 : 3.0;
    r["BarHeight"] = ink ? 5.0 : double.NaN;
    r["BarRadius"] = new CornerRadius(ink ? 0 : 2);
    r["BarMargin"] = new Thickness(0, pine ? 14 : polar ? 12 : 7, 0, pine ? 14 : polar ? 12 : 7);
    r["SymbolRadius"] = new CornerRadius(peach ? 14 : 8);
    r["SymbolFill"] = pine || peach ? r["Subtle"] : Brushes.Transparent;
    r["SelectedSymbolFill"] = peach ? r["Primary"] : pine ? r["Field"] : Brushes.Transparent;
    r["SymbolInk"] = r[pine || peach ? "AccentInk" : "Muted"];
    r["SelectedSymbolInk"] = r[peach ? "WhiteInk" : high ? "SelectionInk" : "AccentInk"];
    r["SelectedBookmark"] = r[high ? "SelectionInk" : "Mark"];
    r["PictureStroke"] = r[peach ? "Highlight" : "Stroke"];

    r["SearchRadius"] = new CornerRadius(ink ? 4 : wheat ? 5 : pine ? 11 : polar ? 8 : peach ? 18 : 6);
    r["ActionRadius"] = new CornerRadius(ink ? 3 : pine ? 9 : peach ? 16 : 5);
    r["CommitFill"] = peach ? r["Primary"] : Brushes.Transparent;
    r["CommitInk"] = r[peach ? "WhiteInk" : "Secondary"];
    r["TabRadius"] = wheat ? new CornerRadius(6, 6, 0, 0) : new CornerRadius(peach ? 14 : pine ? 9 : 4);
    r["TabInset"] = wheat ? new Thickness(1, 6, 1, 0) : new Thickness(1, 4, 1, 4);
    r["TabFill"] = ink || peach ? r["Primary"] : pine || wheat ? r["Selection"] : Brushes.Transparent;
    r["TabInk"] = r[ink || peach ? "WhiteInk" : "AccentInk"];
    r["TabLine"] = ink || peach || pine ? Brushes.Transparent : r[polar ? "LinkInk" : "Accent"];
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
