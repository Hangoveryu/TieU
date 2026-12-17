using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows.Forms;
using TieU.Capture;
using TieU.Input;

namespace TieU.ForegroundLab;

internal sealed class Panel : Form, IMessageFilter
{
  private readonly string key = Guid.NewGuid().ToString("N");
  private readonly Native.WinEvent watch;
  private readonly Process child = new();
  private readonly NotepadTarget? notepad;
  private readonly bool focusOnly;
  private IntPtr root, other, writer, hook;
  private IntPtr[] boxes = Array.Empty<IntPtr>();
  private uint pid;
  private bool interrupted, finished;
  private string stage = "START", normal = "", rich = "";
  private ClipboardLease? lease;
  private FocusCoordinator? focus;
  internal bool Success { get; private set; }

  internal Panel(TestMode mode)
  {
    if (mode == TestMode.Notepad) notepad = new NotepadTarget();
    focusOnly = mode == TestMode.FocusOnly;
    Text = "TieU · 受控前台测试";
    ClientSize = new Size(260, 100);
    if (focusOnly) Controls.Add(new Label
    {
      Dock = DockStyle.Fill,
      TextAlign = ContentAlignment.MiddleCenter,
      Text = "正在验证焦点与窗口定位。\n本轮不会访问剪贴板。"
    });
    StartPosition = FormStartPosition.CenterScreen;
    watch = (_, _, hwnd, _, _, _, _) => { if (!Known(hwnd)) interrupted = true; };
    FormClosing += (_, args) => { if (!finished) { interrupted = true; args.Cancel = true; } };
    Shown += async (_, _) =>
    {
      Application.AddMessageFilter(this);
      try
      {
        await RunAsync();
        Success = true;
      }
      catch (ClipboardRefused error) { Console.Error.WriteLine("REFUSED " + error.Reason); }
      catch (Exception ex)
      {
        Console.Error.WriteLine("FAIL " + stage + " " + ex.GetType().Name +
          (interrupted ? " INTERRUPTED" : "") + (ex.InnerException == null ? "" : " " + ex.InnerException.GetType().Name));
      }
      finally
      {
        if (lease != null)
        {
          var restored = lease.Restore();
          Console.WriteLine("RESTORE " + restored);
          Success &= restored == RestoreResult.Restored;
        }
        focus?.Dispose();
        if (hook != IntPtr.Zero) Native.UnhookWinEvent(hook);
        Native.RemoveProp(Handle, key);
        if (notepad != null)
        {
          bool closed = notepad.CloseKnown(normal, !interrupted && Known(Native.GetForegroundWindow()));
          if (!closed) Console.Error.WriteLine("NOTEPAD LEFT_UNTOUCHED");
          Success &= closed;
          notepad.Dispose();
        }
        else if (pid != 0)
        {
          try
          {
            child.StandardInput.Close();
            Success &= await Task.Run(() => child.WaitForExit(1500)) && child.ExitCode == 0;
          }
          catch { Success = false; }
        }
        child.Dispose();
        Application.RemoveMessageFilter(this);
        finished = true;
        if (Success) Console.WriteLine(focusOnly ? "PASS FOCUS_ONLY" :
          notepad == null ? "PASS CONTROLLED" : "PASS NOTEPAD");
        Close();
      }
    };
  }

  public bool PreFilterMessage(ref Message m)
  {
    if (m.Msg is >= 0x100 and <= 0x109 or 0x201 or 0x204 or 0x207) interrupted = true;
    return false;
  }

  private async Task RunAsync()
  {
    stage = "SETTLE";
    await Task.Delay(50);
    stage = "WAIT";
    // Console launchers do not always transfer foreground rights. The tester may
    // activate this window explicitly. Do not steal focus from an unrelated app.
    var waiting = Stopwatch.StartNew();
    while (focusOnly && !interrupted && Native.GetForegroundWindow() != Handle && waiting.ElapsedMilliseconds < 30000)
      await Task.Delay(50);
    Check(Native.GetForegroundWindow() == Handle && !interrupted);
    stage = "HOTKEY";
    HotKeys();
    if (!focusOnly) await PrepareClipboard();
    stage = "HANDSHAKE";
    Check(!interrupted && Native.GetForegroundWindow() == Handle && Native.SetProp(Handle, key, Handle));
    if (notepad == null) await StartChild();
    else
    {
      stage = "NOTEPAD_START";
      await notepad.StartAsync(Handle);
      pid = notepad.Pid;
      root = notepad.Window;
      boxes = new[] { notepad.Edit };
    }
    hook = Native.SetWinEventHook(3, 3, IntPtr.Zero, watch, 0, 0, 0);
    Check(hook != IntPtr.Zero && Safe() && Native.IsZoomed(root));
    focus = new FocusCoordinator();
    await ActivateFromPanel(root);
    if (notepad == null)
    {
      await ExpectBlocked(3, "READONLY");
      await ExpectBlocked(4, "PASSWORD");
    }

    if (focusOnly) await CheckFocusOnly();
    else await CheckPaste();
    if (notepad != null) return;

    stage = "CHANGE_CONTROL";
    var changed = await CaptureBox(0);
    await SelectBox(1);
    await ExpectRevoked(changed);
    stage = "CHANGE_WINDOW";
    await ActivateFromPanel(root);
    var switched = await CaptureBox(0);
    await ToPanel();
    await ActivateFromPanel(other);
    await ExpectRevoked(switched);
  }

  private async Task PrepareClipboard()
  {
    Check(!focusOnly);
    writer = await ClipboardWriter.GetOwnerAsync();
    Check(Native.OwnedBy(writer, Native.GetCurrentProcessId()));
    stage = "PREFLIGHT";
    lease = ClipboardLease.Acquire(Handle);
  }

  // 无剪贴板模式只验证捕获、窗口切换和失效。还焦在测试端调用同一个 Win32 接口。
  private async Task CheckFocusOnly()
  {
    Check(notepad == null && lease == null && writer == IntPtr.Zero);
    stage = "FOCUS_EDIT";
    var edit = await CaptureBox(0);
    await ReturnFocus(edit, 0);
    stage = "FOCUS_REPEAT";
    await ReturnFocus(edit, 0);
    stage = "FOCUS_RICH";
    var richTarget = await CaptureBox(2);
    await ReturnFocus(richTarget, 2);
  }

  private async Task ReturnFocus(FocusTarget target, int index)
  {
    await ToPanel();
    Check(target.CanPaste && target.Window == root && Native.IsZoomed(root));
    await ActivateFromPanel(root);
    await WaitFor(() => Native.Focused(root, boxes[index], pid));
    await Command("blank");
    Check(target.CanPaste && Native.IsZoomed(root) && Native.Focused(root, boxes[index], pid));
    if (target.IsCaret) Check(Native.AtCaret(boxes[index], target.Anchor!.Value));
  }

  private async Task CheckPaste()
  {
    Check(!focusOnly && lease != null && writer != IntPtr.Zero);
    stage = "CAPTURE_EDIT";
    var first = await CaptureBox(0);
    await ToPanel();
    stage = "PASTE_EDIT";
    await Paste(first, 0);
    await ToPanel();
    stage = "PASTE_REPEAT";
    await Paste(first, 0);
    if (notepad != null) return;
    stage = "CAPTURE_RICH";
    var plain = await CaptureBox(2);
    await ToPanel();
    stage = "PASTE_RICH";
    await Paste(plain, 2);

  }

  private static void HotKeys()
  {
    const string a = "Ctrl+Alt+Shift+F23", b = "Ctrl+Alt+Shift+F22";
    using var second = new GlobalHotKey();
    using (var first = new GlobalHotKey())
    {
      Check(first.TryRegister(a, out _) && second.TryRegister(b, out _));
      Check(!second.TryRegister(a, out _) && second.Current == b);
    }
    Check(second.TryRegister(a, out _) && second.Current == a);
    using var third = new GlobalHotKey();
    Check(third.TryRegister(b, out _));
  }

  private async Task StartChild()
  {
    var info = new ProcessStartInfo(Application.ExecutablePath, "--controlled-child")
    {
      RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
      UseShellExecute = false, CreateNoWindow = true
    };
    info.EnvironmentVariables[Native.Session] = key;
    child.StartInfo = info;
    Check(child.Start());
    pid = (uint)child.Id;
    child.StandardInput.AutoFlush = true;
    var ids = (await Reply(key + " " + Native.GetCurrentProcessId() + " " + Handle.ToInt64(), 5000))
      .Split(' ').Select(s => new IntPtr(long.Parse(s, CultureInfo.InvariantCulture))).ToArray();
    Check(ids.Length == 7 && ids.Distinct().Count() == ids.Length && ids.All(h => Native.OwnedBy(h, pid)));
    root = ids[0];
    other = ids[1];
    boxes = ids.Skip(2).ToArray();
    Check(boxes.Select((box, i) => Native.EditorClass(box, i == 2)).All(ok => ok));
  }

  private async Task<string> Reply(string request, int timeout = 1200)
  {
    child.StandardInput.WriteLine(request);
    var reply = child.StandardOutput.ReadLineAsync();
    Check(await Task.WhenAny(reply, Task.Delay(timeout)) == reply);
    return await reply ?? throw new InvalidOperationException();
  }

  private async Task Command(string request)
  {
    Check(Safe() && await Reply(request) == "ok");
    Check(Safe());
  }

  private bool Known(IntPtr window) => window == Handle ||
    ((window == root || window == other) && Native.OwnedBy(window, pid));

  private bool Safe() => !interrupted && (notepad?.Current ?? !child.HasExited) &&
    Native.IsPanel(Handle, Native.GetCurrentProcessId(), key) &&
    Known(Native.GetForegroundWindow()) && (lease == null || lease.IsCurrent);

  private async Task WaitFor(Func<bool> condition)
  {
    var watch = Stopwatch.StartNew();
    while (true)
    {
      Check(Safe() && watch.ElapsedMilliseconds < 700);
      if (condition()) return;
      await Task.Delay(10);
    }
  }

  private async Task ActivateFromPanel(IntPtr destination)
  {
    Check(Safe() && Native.OwnedBy(destination, pid) && (destination == root || destination == other));
    if (Native.GetForegroundWindow() == destination) return;
    Check(Native.GetForegroundWindow() == Handle && Native.SetForegroundWindow(destination));
    await WaitFor(() => Native.GetForegroundWindow() == destination);
  }

  private async Task ToPanel()
  {
    if (notepad == null) await Command("panel");
    else Check(Safe() && Native.Focused(root, boxes[0], pid) && notepad.AtEnd(normal) &&
      Native.GetForegroundWindow() == root && Native.SetForegroundWindow(Handle));
    await WaitFor(() => Native.GetForegroundWindow() == Handle);
  }

  private async Task SelectBox(int index)
  {
    Check(Native.GetForegroundWindow() == root && Native.EditorClass(boxes[index], index == 2));
    if (notepad == null) await Command("focus " + index);
    else Check(index == 0 && Safe() && notepad.AtEnd(normal));
    await WaitFor(() => Native.Focused(root, boxes[index], pid));
  }

  private async Task ExpectBlocked(int index, string name)
  {
    stage = name;
    await SelectBox(index);
    var target = await focus!.CaptureAsync() ?? throw new InvalidOperationException();
    Check(target.Window == root && !target.CanPaste && Safe());
    if (focusOnly) await Command("blank");
    else Check(await focus.TryPasteAsync(target, 0, Safe) == PasteOutcome.Cancelled);
  }

  private async Task<FocusTarget> CaptureBox(int index)
  {
    await SelectBox(index);
    var box = boxes[index];
    var target = await (notepad == null && !focusOnly ? focus!.CaptureAsync() : ViaHotKey(box)) ??
      throw new InvalidOperationException();
    Check(Safe() && target.Window == root && target.CanPaste && Native.Focused(root, box, pid));
    var anchor = target.Anchor ?? throw new InvalidOperationException();
    if (!(target.IsCaret ? Native.AtCaret(box, anchor) : index == 2))
      throw Fail("_CARET");
    var pointer = PanelPlacement.CapturePointer() ?? throw Fail("_POINTER");
    var bounds = PanelPlacement.GetBounds(pointer, 260, 100, Handle);
    if (!Screen.FromPoint(pointer).WorkingArea.Contains(bounds) || bounds.Contains(pointer))
      throw Fail("_PLACEMENT");
    Bounds = bounds;
    return target;
  }

  private async Task<FocusTarget?> ViaHotKey(IntPtr box)
  {
    // 生产对象不公开其消息窗口。只取刚创建的这个实例，模拟一条发给本进程的 WM_HOTKEY。
    using var binding = new GlobalHotKey();
    Check(binding.TryRegister("Ctrl+Alt+Shift+F23", out _));
    var property = typeof(GlobalHotKey).GetProperty("Handle", BindingFlags.NonPublic | BindingFlags.Instance);
    if (property?.GetValue(binding) is not IntPtr hwnd || !Native.OwnedBy(hwnd, Native.GetCurrentProcessId()))
      throw Fail("_HOTKEY_WINDOW");
    Task<FocusTarget?>? pending = null;
    bool dispatching = true;
    binding.Pressed += () =>
    {
      if (dispatching && pending == null && Safe() && Native.Focused(root, box, pid))
        pending = focus!.CaptureAsync();
      else interrupted = true;
    };
    // 全新绑定的第一个 id 为 1。F23 的虚拟键码为 0x86，三个修饰键共 7。
    Native.SendMessage(hwnd, 0x0312, new IntPtr(1), new IntPtr(0x00860007));
    dispatching = false;
    return await (pending ?? throw Fail("_HOTKEY_EVENT"));
  }

  private async Task Paste(FocusTarget target, int index)
  {
    // 还焦期间允许目标线程暂未收到 WM_SETFOCUS。生产实现会在发送前再核对精确控件。
    bool Valid() => Safe() && target.CanPaste && Native.IsZoomed(root) && Native.EditorClass(boxes[index], index == 2) &&
      (Native.GetForegroundWindow() == Handle || Native.GetForegroundWindow() == root);
    bool Ready() => Valid() && (notepad == null || notepad.AtEnd(normal));
    Check(Ready() && Native.GetForegroundWindow() == Handle);
    var token = lease!.ArmExternal(writer, Native.GetCurrentProcessId());
    uint before = lease.Sequence;
    uint sequence = await lease.WriteAsync(writer, guard => ClipboardWriter.WriteTextAsync(writer, token, guard, before), Ready);
    if (sequence == 0 || sequence != lease.Sequence || !Ready()) throw Fail("_RECEIPT");
    var outcome = await focus!.TryPasteAsync(target, sequence, Ready);
    if (outcome != PasteOutcome.Sent) throw Fail("_" + outcome);
    if (!Valid() || !Native.Focused(root, boxes[index], pid)) throw Fail("_FOCUS");
    if (index == 0) normal += token;
    else rich += token;
    await CheckContents();
  }

  private async Task ExpectRevoked(FocusTarget target)
  {
    await WaitFor(() => !target.CanPaste);
    await ToPanel();
    Check(Native.GetForegroundWindow() == Handle && Native.IsZoomed(root));
    if (focusOnly)
    {
      await Command("blank");
      Check(!target.CanPaste);
      return;
    }
    Check(lease!.Sequence != 0 && await focus!.TryPasteAsync(target, lease.Sequence, Safe) == PasteOutcome.Cancelled);
    Check(Native.GetForegroundWindow() == Handle);
    await CheckContents();
  }

  private Task CheckContents()
  {
    stage += "_CONTENT";
    if (notepad != null)
    {
      Check(Safe() && notepad.AtEnd(normal) && Native.IsZoomed(root) && Native.Focused(root, boxes[0], pid));
      return Task.CompletedTask;
    }
    return Command("check " + normal + " " + rich);
  }

  private InvalidOperationException Fail(string reason)
  {
    stage += reason;
    return new InvalidOperationException();
  }

  private static void Check(bool ok)
  {
    if (!ok) throw new InvalidOperationException();
  }
}
