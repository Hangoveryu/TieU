using System;
using System.Diagnostics;
using System.Threading;

namespace TieU.Capture;

// Starts at the user's click. Both the UI and clipboard STA can check it
// synchronously, even if the UI or the timer thread has stopped responding.
public sealed class ClipboardRequest : IDisposable
{
  private readonly Stopwatch _clock = Stopwatch.StartNew();
  private readonly CancellationTokenSource _stop;
  private readonly int _duration;
  public CancellationToken Token { get; }
  public bool Expired => _clock.ElapsedMilliseconds >= _duration;
  public bool Active => !Token.IsCancellationRequested && !Expired;

  public ClipboardRequest(int milliseconds)
  {
    if (milliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(milliseconds));
    _duration = milliseconds;
    _stop = new CancellationTokenSource(milliseconds);
    Token = _stop.Token;
  }

  public void Cancel() => _stop.Cancel();
  public void Dispose() => _stop.Dispose();
}
