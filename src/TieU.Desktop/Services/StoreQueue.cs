using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using TieU.Capture;
using TieU.Storage;

namespace TieU.Desktop.Services;

// Microsoft.Data.Sqlite has synchronous I/O. The same worker owns the connection from
// creation to close. UI continuations cannot run inside a transaction or block the queue.
internal sealed class StoreQueue : IDisposable
{
  private readonly BlockingCollection<Action<ClipStore>> _jobs = new();
  private readonly TaskCompletionSource<Preferences> _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly TaskCompletionSource<bool> _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
  public Task<Preferences> Ready => _ready.Task;
  internal int Pending => _jobs.Count;

  public StoreQueue(string path)
  {
    new Thread(() => Work(path)) { Name = "TieU history", IsBackground = true }.Start();
  }

  internal static ImagePayload RebuildImage(byte[] png)
  {
    var image = ImageCodec.FromPng(png);
    return new ImagePayload(image.Png, image.Thumbnail, image.Width, image.Height);
  }

  private void Work(string path)
  {
    try
    {
      using (var store = new ClipStore(path, RebuildImage))
      {
        _ready.TrySetResult(Preferences.Read(store));
        foreach (var job in _jobs.GetConsumingEnumerable()) job(store);
      }
      _closed.TrySetResult(true);
    }
    catch (Exception e)
    {
      _jobs.CompleteAdding();
      if (!_ready.TrySetException(e)) _closed.TrySetException(e);
      else _closed.TrySetResult(false);
    }
  }

  public Task<T> Run<T>(Func<ClipStore, T> operation, CancellationToken token = default)
  {
    if (!_ready.Task.IsCompleted || _ready.Task.IsFaulted)
      throw new InvalidOperationException("历史库未就绪");
    if (token.IsCancellationRequested) return Task.FromCanceled<T>(token);
    var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
    try
    {
      _jobs.Add(store =>
      {
        if (token.IsCancellationRequested) { result.TrySetCanceled(); return; }
        try { result.TrySetResult(operation(store)); }
        catch (Exception e) { result.TrySetException(e); }
      });
    }
    catch (InvalidOperationException) { result.TrySetException(new ObjectDisposedException(nameof(StoreQueue))); }
    return token.CanBeCanceled ? CancellableReadAsync(result, token) : result.Task;
  }

  // Only read operations carry a token. Release their callers immediately.
  // A query already executing may finish, but its result cannot replace a
  // cancelled one. Writes always wait for a definitive commit or an error.
  private static async Task<T> CancellableReadAsync<T>(TaskCompletionSource<T> result, CancellationToken token)
  {
    using (token.Register(() => result.TrySetCanceled()))
      return await result.Task.ConfigureAwait(false);
  }

  public Task Execute(Action<ClipStore> operation) =>
    Run(store => { operation(store); return true; });

  public Task CloseAsync()
  {
    _jobs.CompleteAdding();
    return _closed.Task;
  }

  public void Dispose()
  {
    if (!CloseAsync().Wait(2000)) throw new TimeoutException("等待写入超时");
  }
}
