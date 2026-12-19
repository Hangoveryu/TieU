using System;
using System.ComponentModel;
using System.Globalization;
using System.Text;
using System.Windows.Media.Imaging;
using TieU.Storage;

namespace TieU.Desktop.History;

internal sealed class ClipRow : INotifyPropertyChanged
{
  private readonly PagedHistory _list;
  private string _order = "";
  private BitmapSource? _bitmap;
  private bool _requested;

  public ClipRow(int index, PagedHistory list)
  {
    Index = index;
    _list = list;
  }

  public event PropertyChangedEventHandler? PropertyChanged;
  public int Index { get; }
  public ClipItem? Item { get; private set; }
  public string Title { get; private set; } = "正在读取…";
  public string Group { get; private set; } = "";
  public bool HasGroup => Group.Length != 0;
  public string Detail { get; private set; } = "";
  public string SourceName { get; private set; } = "";
  public bool HasSource => SourceName.Length > 0;
  public string LengthHint { get; private set; } = "";
  public string Glyph => Item?.Kind switch { ClipKind.Link => "Link", ClipKind.Image => "Image", _ => "DocumentText" };
  public bool IsImage => Item?.Kind == ClipKind.Image;
  public bool MissingThumbnail { get; private set; }
  public bool IsLink => Item?.Kind == ClipKind.Link;
  public bool Pinned => Item?.Pinned == true;
  public bool CanFold => Pinned && Index == 0 && _list.CanFold;
  public string Note => Item?.Note ?? "";
  public bool HasNote => Note.Length != 0;
  public bool Ready => Item != null;
  public bool IsChosen => _order.Length != 0;
  public string Order => _order;
  public string Shortcut => Index is >= 0 and < 9 ? (Index + 1).ToString() : "";
  public string AccessibleText => (HasNote ? Note + "，" : "") + Title + "，" + SourceName + Detail + (Pinned ? "，已置顶" : "") +
    (IsChosen ? "，合并第 " + Order + " 条" : "");

  public BitmapSource? Thumbnail
  {
    get
    {
      if (IsImage && !_requested)
      {
        _requested = true;
        _list.LoadImage(this);
      }
      return _bitmap;
    }
  }

  internal void SetThumb(BitmapSource? image)
  {
    _bitmap = image;
    if (image == null) { _requested = false; return; }
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Thumbnail)));
  }

  internal void MarkMissing()
  {
    Title = "记录已过期或移除";
    Detail = "按 F5 更新列表";
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
  }

  internal void NoThumbnail()
  {
    MissingThumbnail = true;
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(MissingThumbnail)));
  }

  internal void Populate(ClipItem item, string group, string word, int order)
  {
    Item = item;
    Group = group;
    if (item.Kind == ClipKind.Text && item.Text is { Length: >= 36 } body)
      LengthHint = Encoding.UTF8.GetByteCount(body) == item.ByteCount ? new StringInfo(body).LengthInTextElements + " 字" : "长文本";
    Title = IsImage ? $"图片   {item.Width} × {item.Height}" : DisplayValue(item.Text ?? "", word);
    SourceName = DisplayName(item.Source);
    Detail = Description(item, DateTime.Now);
    _order = order > 0 ? order.ToString() : "";
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
  }

  internal void Choose(int order)
  {
    _order = order > 0 ? order.ToString() : "";
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsChosen)));
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Order)));
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccessibleText)));
  }

  private static string Description(ClipItem item, DateTime now)
  {
    return (item.Source.Length == 0 ? "" : "  ·  ") + RelativeTime(item.CreatedAt, now) +
      (item.Kind == ClipKind.Image ? "  ·  " + FormatBytes(item.ByteCount) : "");
  }

  internal void RefreshTime(DateTime now, long midnight, string header)
  {
    if (Item == null) return;
    if (HasGroup && !Pinned && Item.CreatedAt >= midnight && Group != header)
    {
      Group = header;
      PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Group)));
    }
    string updated = Description(Item, now);
    if (updated == Detail) return;
    Detail = updated;
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Detail)));
    PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(AccessibleText)));
  }

  internal static string DisplayValue(string value, string word)
  {
    int start = 0;
    if (word.Length > 0)
    {
      int found = value.IndexOf(word, StringComparison.OrdinalIgnoreCase);
      if (found > 28) start = found - 12;
      if (start > 0 && char.IsLowSurrogate(value[start])) start--;
    }
    var result = new StringBuilder(110);
    if (start > 0) result.Append('…');
    bool space = false;
    for (int i = start; i < value.Length && result.Length < 110; i++)
    {
      char c = value[i];
      if (char.IsControl(c) || char.IsWhiteSpace(c))
      {
        space = result.Length != 0;
        continue;
      }
      if (c is (>= '\u202a' and <= '\u202e') or (>= '\u2066' and <= '\u2069') or '\u200b' or '\ufeff')
        continue;
      if (space) result.Append(' ');
      result.Append(c);
      space = false;
      if (char.IsHighSurrogate(c) && i + 1 < value.Length && char.IsLowSurrogate(value[i + 1]))
        result.Append(value[++i]);
    }
    return result.Length == 0 ? "空白文本" : result.ToString();
  }

  internal static string SourceLabel(string source)
  {
    string label = DisplayName(source);
    return label is "微信" or "截图工具" && label != source ? label + "（" + source + "）" : label;
  }

  internal static string DisplayName(string source)
  {
    string display = source.ToLowerInvariant() switch
    {
      "notepad" => "记事本", "msedge" => "Edge", "chrome" => "Chrome", "firefox" => "Firefox",
      "code" => "VS Code", "winword" => "Word", "excel" => "Excel", "powerpnt" => "PowerPoint",
      "wechat" or "weixin" => "微信", "qq" => "QQ", "explorer" => "文件资源管理器",
      "devenv" => "Visual Studio", "wps" => "WPS", "msedgewebview2" => "WebView2",
      "snippingtool" or "screensketch" => "截图工具", "mspaint" => "画图",
      _ => source.Length == 0 ? "" : DisplayValue(source, "")
    };
    return display.Length > 28 ? display.Substring(0, char.IsHighSurrogate(display[25]) ? 25 : 26) + "…" : display;
  }

  internal static string RelativeTime(long timestamp, DateTime now)
  {
    var time = DateTimeOffset.FromUnixTimeMilliseconds(timestamp).LocalDateTime;
    var age = now - time;
    if (age.TotalSeconds < 60 && age.TotalSeconds > -60) return "刚刚";
    if (age.TotalMinutes is >= 1 and < 60) return (int)age.TotalMinutes + " 分钟前";
    if (time.Date == now.Date) return time.ToString("HH:mm");
    if (time.Date == now.Date.AddDays(-1)) return "昨天 " + time.ToString("HH:mm");
    return time.ToString(time.Year == now.Year ? "M 月 d 日" : "yyyy-MM-dd");
  }

  internal static string FormatBytes(long bytes) => bytes switch
  {
    < 1024 => bytes + " B",
    < 1048576 => (bytes / 1024d).ToString("0.#", CultureInfo.InvariantCulture) + " KiB",
    _ => (bytes / 1048576d).ToString("0.##", CultureInfo.InvariantCulture) + " MiB"
  };
}
