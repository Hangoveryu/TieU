using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TieU.Capture;
using TieU.Desktop.Services;
using TieU.Storage;

namespace TieU.Desktop.History;

// WPF virtualizes containers. This list also bounds data, decoded thumbnails and queued reads.
// The indexer is synchronous, so a jump returns a placeholder, never a blocking disk operation.
internal sealed class PagedHistory : IList, IDisposable
{
  private const int PageSize = 64;
  private const int MaxPages = 6;
  private readonly Dictionary<int, ClipRow[]> _pages = new();
  private readonly LinkedList<int> _accessed = new();
  private readonly Queue<ClipRow> _images = new();
  private readonly CancellationTokenSource _lifetime = new();
  private readonly StoreQueue _store;
  private readonly ClipQuery _query;
  private readonly Action<Exception> _failed;
  private readonly List<long> _selected;
  private readonly long _midnight = new DateTimeOffset(DateTime.Today).ToUnixTimeMilliseconds();
  public event Action? PageReady;

  public int Count { get; }

  private PagedHistory(StoreQueue store, ClipQuery query, List<long> selected, int count, Action<Exception> failed)
  {
    _store = store;
    _query = query;
    _selected = selected;
    Count = count;
    _failed = failed;
  }

  public static async Task<PagedHistory> OpenAsync(StoreQueue store, ClipQuery query, List<long> selected,
    Action<Exception> failed, CancellationToken token)
  {
    var result = await store.Run(db =>
    {
      var first = db.Find(query, PageSize);
      int count = first.Count < PageSize ? first.Count : db.Count(query);
      return (first, count);
    }, token);
    token.ThrowIfCancellationRequested();
    var list = new PagedHistory(store, query, selected, result.count, failed);
    if (list.Count > 0) list.Fill(list.Allocate(0), result.first, null);
    return list;
  }

  public ClipRow this[int index]
  {
    get
    {
      if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
      int page = index / PageSize;
      if (!_pages.TryGetValue(page, out var rows))
      {
        rows = Allocate(page);
        if (!_lifetime.IsCancellationRequested) _ = LoadPageAsync(page, rows);
      }
      else if (_accessed.Last?.Value != page)
      {
        _accessed.Remove(page);
        _accessed.AddLast(page);
      }
      return rows[index % PageSize];
    }
  }

  private ClipRow[] Allocate(int number)
  {
    int start = number * PageSize;
    var next = Enumerable.Range(start, Math.Min(PageSize, Count - start)).Select(i => new ClipRow(i, this)).ToArray();
    _pages.Add(number, next);
    _accessed.AddLast(number);
    if (_accessed.Count > MaxPages)
    {
      _pages.Remove(_accessed.First!.Value);
      _accessed.RemoveFirst();
    }
    return next;
  }

  private async Task LoadPageAsync(int page, ClipRow[] rows)
  {
    try
    {
      ClipItem? after = _pages.TryGetValue(page - 1, out var previous) ? previous[previous.Length - 1].Item : null;
      int start = page * PageSize;
      int overlap = after == null && start > 0 ? 1 : 0;
      var next = await _store.Run(db => after == null
        ? db.FindAt(_query, start - overlap, PageSize + overlap)
        : db.Find(_query, PageSize, after), _lifetime.Token);
      if (_lifetime.IsCancellationRequested || !_pages.TryGetValue(page, out var live) || rows != live) return;
      if (overlap == 1 && next.Count > 0) after = next[0];
      Fill(rows, overlap == 1 ? next.Skip(1).ToList() : next, after);
      PageReady?.Invoke();
    }
    catch (OperationCanceledException) { }
    catch (Exception e) { if (!_lifetime.IsCancellationRequested) _failed(e); }
  }

  private void Fill(ClipRow[] rows, IReadOnlyList<ClipItem> items, ClipItem? previous)
  {
    string Group(ClipItem clip) => clip.Pinned ? "置顶记录" : clip.CreatedAt >= _midnight ? "今天" : "更早的记录";
    string last = previous == null ? "" : Group(previous);
    for (int i = 0; i < Math.Min(items.Count, rows.Length); i++)
    {
      var item = items[i];
      string group = Group(item);
      rows[i].Populate(item, group == last ? "" : group, _query.Text, _selected.IndexOf(item.Id) + 1);
      last = group;
    }
  }

  public void RefreshChoices()
  {
    foreach (var page in _pages.Values)
      foreach (var row in page)
        if (row.Item != null) row.Choose(_selected.IndexOf(row.Item.Id) + 1);
  }

  internal async void LoadImage(ClipRow row)
  {
    if (_lifetime.IsCancellationRequested || row.Item == null) return;
    try
    {
      var id = row.Item.Id;
      var bytes = await _store.Run(db => db.GetThumbnail(id), _lifetime.Token);
      if (bytes == null || _lifetime.IsCancellationRequested) return;
      var image = await Task.Run(() => ImageCodec.Decode(bytes), _lifetime.Token);
      if (_lifetime.IsCancellationRequested) return;
      row.SetThumb(image);
      _images.Enqueue(row);
      while (_images.Count > 20) _images.Dequeue().SetThumb(null);
    }
    catch (OperationCanceledException) { }
    catch (Exception e) { if (!_lifetime.IsCancellationRequested) _failed(e); }
  }

  public void Dispose()
  {
    _lifetime.Cancel();
    _images.Clear();
    _pages.Clear();
    _accessed.Clear();
    PageReady = null;
  }

  object? IList.this[int index] { get => this[index]; set => throw new NotSupportedException(); }
  public int IndexOf(object? value) => value is ClipRow row && row.Index >= 0 && row.Index < Count &&
    _pages.TryGetValue(row.Index / PageSize, out var entries) && entries[row.Index % PageSize] == row ? row.Index : -1;
  public bool Contains(object? value) => IndexOf(value) >= 0;
  public IEnumerator GetEnumerator() { for (int i = 0; i < Count; i++) yield return this[i]; }
  public void CopyTo(Array array, int index) { for (int i = 0; i < Count; i++) array.SetValue(this[i], i + index); }
  public bool IsFixedSize => true;
  public bool IsReadOnly => true;
  public bool IsSynchronized => false;
  public object SyncRoot => this;
  int IList.Add(object? value) => throw new NotSupportedException();
  void IList.Clear() => throw new NotSupportedException();
  void IList.Insert(int index, object? value) => throw new NotSupportedException();
  void IList.Remove(object? value) => throw new NotSupportedException();
  void IList.RemoveAt(int index) => throw new NotSupportedException();
}
