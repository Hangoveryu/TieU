namespace TieU.Storage;

public enum ClipKind { Text, Link, Image }
public enum ClipFilter { All, Text, Link, Image, Pinned }

public sealed class ClipQuery
{
  public string Text { get; set; } = "";
  public string Source { get; set; } = "";
  public long Since { get; set; }
  public ClipFilter Filter { get; set; }
  public bool HidePinned { get; set; }
}

public sealed class ImagePayload(byte[] png, byte[] thumbnail, int width, int height)
{
  public byte[] Png { get; } = png;
  public byte[] Thumbnail { get; } = thumbnail;
  public int Width { get; } = width;
  public int Height { get; } = height;
}

public sealed class ClipItem
{
  public long Id { get; internal set; }
  public long CreatedAt { get; internal set; }
  public bool Pinned { get; internal set; }
  public ClipKind Kind { get; internal set; }
  public string Source { get; internal set; } = "";
  public string Note { get; internal set; } = "";
  public string? Text { get; internal set; }
  public byte[]? Png { get; internal set; }
  public int Width { get; internal set; }
  public int Height { get; internal set; }
  public long ByteCount { get; internal set; }
  internal byte[]? Thumbnail { get; set; }
  internal byte[]? UndoDigest { get; set; }
  internal long UndoPinRank { get; set; }
  internal long? CursorPinRank { get; set; }
}

public sealed class ImportResult
{
  public int Added { get; internal set; }
  public int Merged { get; internal set; }
  public int Images { get; internal set; }
  public int Settings { get; internal set; }
  public bool IsLegacy { get; internal set; }
}

/// <summary>仅用于一次清空确认。只保留数量和版本，不复制历史内容或保留数据库连接。</summary>
public sealed class ClearPlan
{
  public int Count { get; }
  internal object Owner { get; }
  internal long Changes { get; }
  internal long Version { get; }

  internal ClearPlan(int count, object owner, long changes, long version)
  {
    Count = count;
    Owner = owner;
    Changes = changes;
    Version = version;
  }
}
