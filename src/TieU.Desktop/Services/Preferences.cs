using System;
using System.Globalization;
using TieU.Capture;
using TieU.Input;
using TieU.Storage;

namespace TieU.Desktop.Services;

internal sealed class Preferences
{
  public const string DefaultKey = "Alt+C";
  public bool UseWinV { get; set; }
  public string Theme { get; set; } = "system";
  public string ThemePreset { get; set; } = "sky";
  public string Shortcut { get; set; } = DefaultKey;
  public bool ProtectSecrets { get; set; } = true;
  public bool RememberSource { get; set; } = true;
  public bool CaptureImages { get; set; } = true;
  public bool CaptureImageFiles { get; set; } = true;
  public bool AutoPaste { get; set; } = true;
  public bool WindowPaste { get; set; } = true;
  public bool Motion { get; set; } = true;
  public bool PinsCollapsed { get; set; }
  public bool HoverPreview { get; set; } = true;
  public string Excluded { get; set; } = "";
  public int Days { get; set; } = 5;
  public int Width { get; set; } = 414;
  public int Height { get; set; } = 544;
  public long PauseUntil { get; set; }
  public bool IsPaused => PauseUntil > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

  public CapturePolicy CapturePolicy =>
    new(IsPaused, ProtectSecrets, RememberSource, CaptureImages, Excluded, CaptureImageFiles);

  public static Preferences Read(ClipStore db)
  {
    var p = new Preferences();
    p.UseWinV = db.GetSetting("use_win_v") == "1";
    string? theme = db.GetSetting("theme");
    if (theme is "light" or "dark") p.Theme = theme;
    string? preset = db.GetSetting("theme_preset");
    if (preset != null && ClipStore.IsThemePreset(preset)) p.ThemePreset = preset;
    if (GlobalHotKey.TryNormalize(db.GetSetting("shortcut") ?? "", out string normalized))
      p.Shortcut = normalized;
    string? days = db.GetSetting("retention_days");
    if (days != null && ClipStore.IsRetentionDays(days))
      p.Days = int.Parse(days, CultureInfo.InvariantCulture);
    if (int.TryParse(db.GetSetting("width"), out int w) && w is >= 328 and <= 1920) p.Width = w;
    if (int.TryParse(db.GetSetting("height"), out int h) && h is >= 380 and <= 2160) p.Height = h;
    string? pause = db.GetSetting("pause_until");
    // A malformed pause must not turn capture back on or crash the time formatter.
    if (pause != null)
      p.PauseUntil = long.TryParse(pause, NumberStyles.None, CultureInfo.InvariantCulture, out long until)
        && until <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
        && until.ToString(CultureInfo.InvariantCulture) == pause ? until : long.MaxValue;
    p.ProtectSecrets = db.GetSetting("protect") != "0";
    // Missing values use first-run defaults. A damaged opt-out is never consent.
    p.RememberSource = db.GetSetting("source") is null or "1";
    p.CaptureImages = db.GetSetting("images") is null or "1";
    p.CaptureImageFiles = db.GetSetting("image_files") is null or "1";
    p.AutoPaste = db.GetSetting("paste") is null or "1";
    p.WindowPaste = db.GetSetting("window_paste") is null or "1";
    p.Motion = db.GetSetting("motion") != "0";
    p.PinsCollapsed = db.GetSetting("pins_collapsed") == "1";
    p.HoverPreview = db.GetSetting("hover_preview") is null or "1";
    string excluded = db.GetSetting("excluded") ?? "";
    // Do not silently enable capture if an exclusion rule cannot be parsed.
    _ = CapturePolicy.ParseExclusions(excluded);
    p.Excluded = excluded;
    return p;
  }
}
