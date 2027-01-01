namespace TieU.Capture;

/// <summary>Result of one automatic write. Never includes clipboard data or application names.</summary>
public enum SyncWriteStatus
{
  Cancelled,
  Updated,
  Changed,
  Busy,
  Protected,
  FileOperation,
  UnknownFormat,
  UnknownSource
}
