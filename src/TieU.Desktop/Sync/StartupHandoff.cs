using System.Collections.Generic;
using TieU.Storage;

namespace TieU.Desktop.Sync;

// One authenticated initial queue drain at Windows logon. The grant is bound
// to the original clipboard generation, independent of the 30 s live path.
internal sealed class StartupHandoff(uint sequence, long connectedAt)
{
  private SyncText? _pending;
  private long _desktopAt;
  public bool Accepting { get; private set; } = true;
  public bool Pending => _pending != null;
  public bool Transient { get; private set; }

  // An empty final page must not restore a clip removed during the drain.
  public void Recheck(ClipStore store)
  {
    if (_pending != null && !Transient && !store.HasPhoneRow(_pending)) _pending = null;
  }

  public SyncText? Select(uint current, bool enabled, SyncText[] incoming,
    SyncText? accepted, IReadOnlyList<SyncText> outgoing, long cutoff)
  {
    // Even a filtered or replayed later row invalidates a full-page candidate.
    if (incoming.Length != 0) _pending = null;
    foreach (var item in outgoing)
      if (!item.Historical && item.CreatedAt > _desktopAt) _desktopAt = item.CreatedAt;
    bool full = incoming.Length == ClipStore.SyncBatch;
    if (Accepting)
    {
      // Only historical rows can precede the final offer. A live copy ends the drain.
      foreach (var item in incoming)
      {
        if (item.Historical) continue;
        if (item.Startup && item == accepted && item.CreatedAt <= connectedAt &&
            !item.Reconnect && !item.VerificationCode)
        {
          _pending = item;
          Transient = item.CreatedAt < cutoff;
        }
        Accepting = false;
        break;
      }
      if (!full) Accepting = false;
    }
    if (!enabled || sequence != current || _pending?.CreatedAt <= _desktopAt) _pending = null;
    if (full || outgoing.Count == ClipStore.SyncBatch) return null;
    var winner = _pending;
    _pending = null;
    return winner;
  }
}
