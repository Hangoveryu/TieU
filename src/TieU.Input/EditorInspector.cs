using System;
using System.Diagnostics;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;

namespace TieU.Input;

// 外部提供程序可能永久阻塞。只保留一个 MTA 工作槽，超时后结果作废，不排队、不发键。
internal sealed class EditorInspector : IEditorInspector
{
  private readonly Func<WindowIdentity?, EditorEvidence?> inspect;
  private int busy;
  private volatile bool disposed;

  internal EditorInspector() : this(Inspect) { }
  internal EditorInspector(Func<WindowIdentity?, EditorEvidence?> inspect) => this.inspect = inspect;

  public void WarmUp() => _ = Start(null);

  public async Task<EditorEvidence?> InspectAsync(WindowIdentity target, int budgetMs, CancellationToken cancellation)
  {
    if (budgetMs <= 0 || cancellation.IsCancellationRequested || disposed) return null;
    var clock = Stopwatch.StartNew();
    var task = Start(target);
    if (task == null) return null;
    await Task.WhenAny(task, Task.Delay(budgetMs, cancellation));
    if (!task.IsCompleted || disposed || cancellation.IsCancellationRequested || clock.ElapsedMilliseconds >= budgetMs)
      return null;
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

  private static EditorEvidence? Inspect(WindowIdentity? target)
  {
    if (target == null)
    {
      // 只初始化标识常量，不在用户唤起前获取外部焦点、元素或文本。
      _ = ControlType.Edit.Id;
      _ = ValuePattern.IsReadOnlyProperty.Id;
      _ = AutomationElement.IsPasswordProperty.Id;
      return null;
    }
    if (Native.GetForegroundWindow() != target.Root) return null;
    var element = AutomationElement.FocusedElement;
    if (element == null) return null;
    object Read(AutomationProperty property) => element.GetCurrentPropertyValue(property, true);
    if (Read(AutomationElement.ProcessIdProperty) is not int pid || pid != target.ProcessId ||
        Read(AutomationElement.ControlTypeProperty) is not ControlType kind ||
        (kind != ControlType.Edit && kind != ControlType.Document)) return null;
    if (Read(AutomationElement.NativeWindowHandleProperty) is int handle && handle != 0 &&
        Native.GetAncestor(new IntPtr(handle), Native.ParentRoot) != target.Root) return null;
    if (Read(AutomationElement.ClassNameProperty) is string className && WindowsFocusSystem.LooksLikeTerminal(className))
      return null;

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
    bool writable = safe && IsWritable(element, Read(ValuePattern.IsReadOnlyProperty));
    int[] identity = element.GetRuntimeId() ?? Array.Empty<int>();
    // 浏览器内多个编辑器可共用同一 HWND，探测过程中也可能切换标签或元素。
    var latest = AutomationElement.FocusedElement;
    if (latest == null || !identity.SequenceEqual(latest.GetRuntimeId()) || Native.GetForegroundWindow() != target.Root)
      return null;
    return new EditorEvidence(identity, kind.Id, anchor, writable && anchor != null);
  }

  private static bool IsWritable(AutomationElement element, object readOnly)
  {
    if (readOnly is bool value) return !value;
    return element.TryGetCurrentPattern(TextPattern.Pattern, out var pattern) && pattern is TextPattern text &&
      text.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is false;
  }

  public void Dispose() => disposed = true;
}
