using System;
using System.Drawing;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace TieU.ForegroundLab;

// 仅子进程。匿名管道只收控制命令和合成测试串，只回复本进程窗口标识和真假。
internal sealed class Editor : Form, IMessageFilter
{
  private readonly Form other = new PassiveWindow { Text = "TieU · 切窗测试", ClientSize = new Size(260, 110) };
  private readonly TextBoxBase[] boxes =
  {
    new TextBox(), new TextBox(), new RichTextBox { DetectUrls = false, EnableAutoDragDrop = false },
    new TextBox { ReadOnly = true }, new TextBox { PasswordChar = '*' }
  };
  private bool interrupted;

  internal Editor(IntPtr panel, uint pid, string secret)
  {
    Text = "TieU · 合成输入测试";
    WindowState = FormWindowState.Maximized;
    for (int i = 0; i < boxes.Length; i++)
    {
      var box = boxes[i];
      box.SetBounds(36, 48 + i * 60, 460, 40);
      box.ShortcutsEnabled = false;
      Controls.Add(box);
    }
    Shown += async (_, _) =>
    {
      Application.AddMessageFilter(this);
      try
      {
        if (!Native.IsPanel(panel, pid, secret) ||
            Native.SendMessage(boxes[2].Handle, 0x0459, new IntPtr(1), IntPtr.Zero) != IntPtr.Zero ||
            (Native.SendMessage(boxes[2].Handle, 0x045a, IntPtr.Zero, IntPtr.Zero).ToInt64() & 1) == 0) return;
        other.Show();
        Console.WriteLine(string.Join(" ", new[] { Handle, other.Handle }.Concat(boxes.Select(box => box.Handle))));
        while (await Task.Run(Console.ReadLine) is string request && request != "exit")
        {
          var front = Native.GetForegroundWindow();
          bool ok = !interrupted && Native.IsPanel(panel, pid, secret);
          string[] fields = request.Split(' ');
          if (ok && fields.Length == 2 && fields[0] == "focus" && int.TryParse(fields[1], out int i) &&
              i >= 0 && i < boxes.Length)
          {
            ok = front == Handle && boxes[i].Focus();
            if (ok) boxes[i].Select(boxes[i].TextLength, 0);
          }
          else if (ok && request == "panel")
            ok = (front == Handle || front == other.Handle) && Native.SetForegroundWindow(panel);
          else if (ok && request == "blank")
            ok = boxes.All(box => box.TextLength == 0);
          else if (ok && fields.Length == 3 && fields[0] == "check")
            ok = boxes[0].Text == fields[1] && boxes[2].Text == fields[2] &&
              boxes[1].TextLength == 0 && boxes[3].TextLength == 0 && boxes[4].TextLength == 0;
          else ok = false;
          Console.WriteLine(ok ? "ok" : "stop");
        }
      }
      catch { }
      finally
      {
        Application.RemoveMessageFilter(this);
        other.Dispose();
        Close();
      }
    };
  }

  // 子窗口收到用户输入时停止测试。只检查本进程消息类别，不读键值。
  public bool PreFilterMessage(ref Message m)
  {
    if (m.Msg is >= 0x100 and <= 0x109 or 0x201 or 0x204 or 0x207 or 0x007b)
    {
      interrupted = true;
      return true;
    }
    return false;
  }

  private sealed class PassiveWindow : Form
  {
    protected override bool ShowWithoutActivation => true;
  }
}
