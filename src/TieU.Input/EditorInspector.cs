using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using System.Windows.Automation.Text;

namespace TieU.Input;

// 外部提供程序可能永久阻塞。只保留一个 MTA 工作槽，超时后结果作废，不排队、不发键。
internal sealed class EditorInspector : IEditorInspector
{
  private readonly Func<WindowIdentity?, EditorEvidence?> inspect;
  private int busy;
  private volatile bool disposed;
  private Task? initializing;

  internal EditorInspector() : this(Inspect) { }
  internal EditorInspector(Func<WindowIdentity?, EditorEvidence?> inspect) => this.inspect = inspect;

  // A slow UIA tree build must not monopolize the lightweight Win32 focus check.
  internal static EditorInspector WindowProbe() => new(target =>
  {
    if (target == null || !target.AllowWindow || Native.GetForegroundWindow() != target.Root) return null;
    var role = WindowEditor.FocusedRole(target.Focus);
    if (role != WindowEditor.Match.Text) return null;
    return WindowEditor.ForWindow(role);
  });

  public void WarmUp() => initializing ??= Start(null);

  public async Task<EditorEvidence?> InspectAsync(WindowIdentity target, int budgetMs, CancellationToken cancellation)
  {
    if (budgetMs <= 0 || cancellation.IsCancellationRequested || disposed) return null;
    var clock = Stopwatch.StartNew();
    var limit = Task.Delay(budgetMs, cancellation);
    // First-use initialization may still own the single MTA slot when the
    // first shortcut arrives. Share its original time budget, never queue
    // behind a request to an actual editor.
    if (initializing is { IsCompleted: false } warm)
    {
      await Task.WhenAny(warm, limit);
      if (limit.IsCompleted || clock.ElapsedMilliseconds >= budgetMs || disposed ||
          cancellation.IsCancellationRequested) return null;
    }
    var task = Start(target);
    if (task == null) return target.AllowWindow && !disposed ? EditorEvidence.ProviderBusy : null;
    await Task.WhenAny(task, limit);
    if (disposed || cancellation.IsCancellationRequested) return null;
    // A completed rejection, even a late one, must never become a request
    // to retry with less information. The coordinator owns the final deadline.
    if (!task.IsCompleted) return target.AllowWindow ? EditorEvidence.ProviderBusy : null;
    if (clock.ElapsedMilliseconds >= budgetMs) return null;
    return await task;
  }

  private Task<EditorEvidence?>? Start(WindowIdentity? source)
  {
    if (disposed || Interlocked.CompareExchange(ref busy, 1, 0) != 0) return null;
    var completion = new TaskCompletionSource<EditorEvidence?>(TaskCreationOptions.RunContinuationsAsynchronously);
    try
    {
      var worker = new Thread(() =>
      {
        EditorEvidence? evidence = null;
        try { evidence = inspect(source); }
        catch (Exception) { /* 目标关闭、拒绝访问、COM 提供程序出错均降级为仅复制。 */ }
        finally
        {
          if (evidence == EditorEvidence.Rejected) source?.Deny();
          Interlocked.Exchange(ref busy, 0);
          completion.TrySetResult(evidence);
        }
      }) { Name = "TieU.EditorEvidence", IsBackground = true };
      worker.SetApartmentState(ApartmentState.MTA);
      worker.Start();
      return completion.Task;
    }
    catch (Exception)
    {
      Interlocked.Exchange(ref busy, 0);
      return null;
    }
  }

  private static CacheRequest Properties()
  {
    var request = new CacheRequest { TreeScope = TreeScope.Element, TreeFilter = Automation.RawViewCondition };
    foreach (var property in new[] {
      AutomationElement.ProcessIdProperty, AutomationElement.ControlTypeProperty,
      AutomationElement.NativeWindowHandleProperty, AutomationElement.ClassNameProperty,
      AutomationElement.BoundingRectangleProperty, AutomationElement.IsEnabledProperty,
      AutomationElement.IsOffscreenProperty, AutomationElement.IsPasswordProperty,
      AutomationElement.HasKeyboardFocusProperty, ValuePattern.IsReadOnlyProperty
    }) request.Add(property);
    return request;
  }

  private static EditorEvidence? Inspect(WindowIdentity? target)
  {
    if (target == null)
    {
      // Initialize UIA on the desktop root only. Never inspect the active
      // program, its children or its values before the user invokes the panel.
      using (Properties().Activate()) _ = AutomationElement.RootElement.GetRuntimeId();
      _ = TextPattern.Pattern.Id;
      return null;
    }
    if (Native.GetForegroundWindow() != target.Root) return null;
    AutomationElement? element;
    using (Properties().Activate()) element = AutomationElement.FocusedElement;
    if (element == null)
    {
      if (!target.AllowWindow) return null;
      var match = WindowEditor.FocusedRole(target.Focus);
      return match == WindowEditor.Match.Text ? WindowEditor.ForWindow(match) : null;
    }
    object Read(AutomationProperty property) => element.GetCachedPropertyValue(property, true);
    if (Read(AutomationElement.ProcessIdProperty) is not int pid || pid != target.ProcessId ||
        Read(AutomationElement.ControlTypeProperty) is not ControlType kind) return null;
    bool webGroup = target.Chromium && kind == ControlType.Group;
    bool container = kind == ControlType.Custom || kind == ControlType.Pane || kind == ControlType.Window;
    if (kind != ControlType.Edit && kind != ControlType.Document && !webGroup && !container) return null;
    if (Read(AutomationElement.NativeWindowHandleProperty) is int handle && handle != 0 &&
        Native.GetAncestor(new IntPtr(handle), Native.ParentRoot) != target.Root) return null;
    if (Read(AutomationElement.ClassNameProperty) is string className && WindowsFocusSystem.LooksLikeTerminal(className))
      return EditorEvidence.Rejected;
    if (Read(AutomationElement.IsPasswordProperty) is true ||
        Read(AutomationElement.IsEnabledProperty) is false ||
        Read(AutomationElement.IsOffscreenProperty) is true) return EditorEvidence.Rejected;

    Rectangle? anchor = null;
    if (Read(AutomationElement.BoundingRectangleProperty) is System.Windows.Rect r &&
        r.Width > 0 && r.Height > 0 && r.Width < 100000 && r.Height < 100000 &&
        Math.Abs(r.Left) < 1000000 && Math.Abs(r.Top) < 1000000)
    {
      var box = Rectangle.FromLTRB((int)Math.Floor(r.Left), (int)Math.Floor(r.Top),
        (int)Math.Ceiling(r.Right), (int)Math.Ceiling(r.Bottom));
      if (Native.GetWindowRect(target.Root, out var frame) && box.IntersectsWith(frame.Bounds)) anchor = box;
    }

    // unsupported 与 false 不能互换。只查询属性，绝不调用 Value/GetText、Name 或标题。
    bool safe = Read(AutomationElement.IsEnabledProperty) is true &&
      Read(AutomationElement.IsOffscreenProperty) is false &&
      Read(AutomationElement.IsPasswordProperty) is false &&
      Read(AutomationElement.HasKeyboardFocusProperty) is true;
    object readOnly = Read(ValuePattern.IsReadOnlyProperty);
    bool documentShell = kind == ControlType.Document &&
      Read(AutomationElement.HasKeyboardFocusProperty) is false;
    if (!documentShell && readOnly is true) return EditorEvidence.Rejected;
    if (container || documentShell)
    {
      // Some renderers report the outer read-only document, not the actual
      // focused edit. An inner focused text role can disambiguate that case.
      if (!target.AllowWindow) return null;
      var role = WindowEditor.FocusedRole(target.Focus);
      return WindowEditor.ForHost(kind.Id, element.GetRuntimeId(), role, documentShell,
        safe, readOnly is true, anchor);
    }
    TextPattern? pattern = null;
    if (safe && readOnly is not true && (webGroup || (target.Chromium && !target.Embedded) || readOnly is not bool) &&
        element.TryGetCurrentPattern(TextPattern.Pattern, out var available))
      pattern = available as TextPattern;
    bool patternWritable = pattern != null && (webGroup || readOnly is not bool) &&
      pattern.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is false;
    bool writable = safe && readOnly is not true && (readOnly is false || patternWritable);
    Rectangle? caret = writable && anchor.HasValue && pattern != null ? CaretOf(pattern, anchor.Value) : null;
    // Chromium exposes a contenteditable surface as Group. A focusable group
    // by itself is not a text input. Require both editable text and a caret.
    if (webGroup && (!patternWritable || !caret.HasValue)) return EditorEvidence.Rejected;
    if (target.AllowWindow && kind == ControlType.Edit && safe && readOnly is not true &&
        (!writable || anchor == null) && (pattern == null || patternWritable || readOnly is false))
    {
      var role = WindowEditor.FocusedRole(target.Focus);
      if (role == WindowEditor.Match.Text)
        return WindowEditor.ForHost(kind.Id, element.GetRuntimeId(), role, false, true, false, anchor);
    }
    int[] identity = element.GetRuntimeId() ?? Array.Empty<int>();
    // 浏览器内多个编辑器可共用同一 HWND，探测过程中也可能切换标签或元素。
    var latest = AutomationElement.FocusedElement;
    if (latest == null || !identity.SequenceEqual(latest.GetRuntimeId()) || Native.GetForegroundWindow() != target.Root)
      return null;
    return new EditorEvidence(identity, kind.Id, anchor, writable && anchor != null, caret);
  }

  private static Rectangle? CaretOf(TextPattern text, Rectangle control)
  {
    try
    {
      var spans = text.GetSelection();
      if (spans.Length != 1 || spans[0].CompareEndpoints(TextPatternRangeEndpoint.Start, spans[0],
            TextPatternRangeEndpoint.End) != 0) return null;
      var rectangles = spans[0].GetBoundingRectangles();
      if (rectangles.Length != 1) return null;
      return CaretBounds(rectangles[0], control);
    }
    catch (InvalidOperationException) { return null; }
    catch (NotSupportedException) { return null; }
    catch (System.Runtime.InteropServices.COMException) { return null; }
  }

  internal static Rectangle? CaretBounds(System.Windows.Rect area, Rectangle control)
  {
    if (!(area.Width >= 0 && area.Width <= 6 && area.Height >= 1 && area.Height <= 512 &&
        Math.Abs(area.Left) < 1000000 && Math.Abs(area.Top) < 1000000)) return null;
    int x = (int)Math.Floor(area.Left);
    var caret = Rectangle.FromLTRB(x, (int)Math.Floor(area.Top),
      Math.Max(x + 1, (int)Math.Ceiling(area.Right)), (int)Math.Ceiling(area.Bottom));
    return control.IntersectsWith(caret) ? caret : null;
  }

  public void Dispose() => disposed = true;
}
