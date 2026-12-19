using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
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
  private readonly LinkedList<int> _pending = new();
  private int _selectionPage = -1;
  private bool _draining;
  private readonly Queue<ClipRow> _images = new();
  private readonly CancellationTokenSource _lifetime = new();
  private readonly StoreQueue _store;
  private readonly IReadOnlyList<long> _order;
  private readonly string _term;
  private readonly Action<Exception> _failed;
  private readonly List<long> _selected;
  private readonly long _midnight = new DateTimeOffset(DateTime.Today).ToUnixTimeMilliseconds();
  public event Action? PageReady;

  public int Count => _order.Count;
  internal int HiddenPins { get; private set; }
  internal bool CanFold { get; private set; }
  internal long IdAt(int index) => _order[index];

  // WPF keeps the selected object even after its container is recycled. An
  // evicted placeholder would never finish loading when the user scrolls back.
  public void KeepSelection(int index) => _selectionPage = index < 0 ? -1 : index / PageSize;

  private PagedHistory(StoreQueue store, string term, List<long> selected, IReadOnlyList<long> order, Action<Exception> failed)
  {
    _store = store;
    _term = term;
    _selected = selected;
    _order = order;
    _failed = failed;
  }

  public static async Task<PagedHistory> OpenAsync(StoreQueue store, ClipQuery query, List<long> selected,
    Action<Exception> failed, CancellationToken token)
  {
    var (result, hidden) = await store.Run(db =>
      (db.ReadPanel(query, PageSize), query.HidePinned ? db.CountPinned() : 0), token);
    token.ThrowIfCancellationRequested();
    var list = new PagedHistory(store, query.Text, selected, result.order, failed)
    {
      HiddenPins = hidden,
      CanFold = query.Filter == ClipFilter.All && query.Text.Length == 0 && query.Since == 0 && query.Source.Length == 0
    };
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
        if (!_lifetime.IsCancellationRequested)
        {
          _pending.AddLast(page);
          if (!_draining) _ = DrainAsync();
        }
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
      var expired = _accessed.First!;
      if (expired.Value == _selectionPage) expired = expired.Next!;
      _pages.Remove(expired.Value);
      _pending.Remove(expired.Value);
      _accessed.Remove(expired);
    }
    return next;
  }

  private async Task DrainAsync()
  {
    // Measurement, automation and a moving scrollbar may request thousands of
    // indexes within one dispatcher turn. Keep only live pages, newest first.
    _draining = true;
    try
    {
      await Dispatcher.Yield(DispatcherPriority.DataBind);
      while (!_lifetime.IsCancellationRequested && _pending.Last is { } latest)
      {
        _pending.RemoveLast();
        if (_pages.TryGetValue(latest.Value, out var rows))
          await LoadPageAsync(latest.Value, rows);
      }
    }
    finally { _draining = false; }
  }

  private async Task LoadPageAsync(int page, ClipRow[] rows)
  {
    try
    {
      int start = page * PageSize;
      int overlap = start > 0 ? 1 : 0;
      var next = await _store.Run(db => db.ReadPage(_order, start - overlap, PageSize + overlap, _term), _lifetime.Token);
      if (_lifetime.IsCancellationRequested || !_pages.TryGetValue(page, out var live) || rows != live) return;
      Fill(rows, next, overlap == 1 ? next[0] : null, overlap);
      PageReady?.Invoke();
    }
    catch (OperationCanceledException) { }
    catch (Exception e) { if (!_lifetime.IsCancellationRequested) _failed(e); }
  }

  private void Fill(ClipRow[] rows, IReadOnlyList<ClipItem?> items, ClipItem? previous, int skip = 0)
  {
    string header = DayLabel(_midnight, DateTime.Now);
    string Group(ClipItem clip) => clip.Pinned ? "置顶记录" : clip.CreatedAt >= _midnight ? header : "更早的记录";
    string last = previous == null ? "" : Group(previous);
    for (int i = 0; i < rows.Length; i++)
    {
      var item = items[skip + i];
      if (item == null) { rows[i].MarkMissing(); continue; }
      string group = Group(item);
      rows[i].Populate(item, group == last ? "" : group, _term, _selected.IndexOf(item.Id) + 1);
      last = group;
    }
  }

  internal static string DayLabel(long midnight, DateTime now)
  {
    DateTime day = DateTimeOffset.FromUnixTimeMilliseconds(midnight).LocalDateTime.Date;
    if (day == now.Date) return "今天";
    if (day == now.Date.AddDays(-1)) return "昨天";
    return day.ToString(day.Year == now.Year ? "M 月 d 日" : "yyyy-MM-dd");
  }

  // Update in-memory labels only. A timer must not query the database or move
  // items under the pointer while the user holds a panel open overnight.
  internal void RefreshTimes(DateTime now)
  {
    string header = DayLabel(_midnight, now);
    foreach (var page in _pages.Values)
      foreach (var row in page)
        row.RefreshTime(now, _midnight, header);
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
      if (_lifetime.IsCancellationRequested) return;
      if (bytes == null) { row.NoThumbnail(); return; }
      var image = await Task.Run(() => ImageCodec.Decode(bytes), _lifetime.Token);
      if (_lifetime.IsCancellationRequested) return;
      row.SetThumb(image);
      _images.Enqueue(row);
      while (_images.Count > 20) _images.Dequeue().SetThumb(null);
    }
    catch (OperationCanceledException) { }
    // A thumbnail is disposable. One corrupt preview must not hide unrelated history.
    catch (Exception) { if (!_lifetime.IsCancellationRequested) row.NoThumbnail(); }
  }

  public void Dispose()
  {
    _lifetime.Cancel();
    _images.Clear();
    _pages.Clear();
    _accessed.Clear();
    _pending.Clear();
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
