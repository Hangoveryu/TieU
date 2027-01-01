namespace TieU.Storage;

/// <summary>单一配对会话中的一条纯文本。序号允许跳号，时间为 UTC Unix 毫秒。</summary>
public sealed class SyncText(long sequence, long createdAt, string text, bool historical, bool verificationCode = false,
  bool reconnect = false, bool startup = false)
{
  public long Sequence { get; } = sequence;
  public long CreatedAt { get; } = createdAt;
  public string Text { get; } = text;
  public bool Historical { get; } = historical;
  // Only carried on explicitly allowed phone uploads. Never persisted or forwarded.
  public bool VerificationCode { get; } = verificationCode;
  // One phone copy selected during automatic reconnect. Never persisted or forwarded.
  public bool Reconnect { get; } = reconnect;
  // Negotiated once on Windows logon. Not a timestamp override or a stored flag.
  public bool Startup { get; } = startup;
}
