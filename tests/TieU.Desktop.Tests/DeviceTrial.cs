using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows.Media.Imaging;
using TieU.Desktop.Services;
using TieU.Desktop.Sync;
using TieU.Storage;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  // A real phone may pair only during this explicitly requested private-station test.
  // No capture monitor, hotkeys, clipboard writes, production profile or raw phone output.
  private static async Task DeviceTrial()
  {
    Check(Console.IsInputRedirected && Console.IsOutputRedirected, "requires trial launcher");
    var files = new AppFiles(Folder, true);
    using var data = new StoreQueue(files.Database);
    using var session = new HistorySession(files, data, await data.Ready);
    using var sync = new LanSync(session, () => { }, inbound: s => s is "TieU1" or "TieU2" or "TieU4");
    await data.Execute(db => db.RecordText("贴友 · 电脑历史", "Sample", LanSync.Now - 60000));
    try
    {
      await sync.InviteAsync(LanSync.Addresses().First(), true);
      var png = new PngBitmapEncoder();
      png.Frames.Add(BitmapFrame.Create(OfflineQr.Create(sync.Code ?? throw new IOException())!));
      using (var stream = new MemoryStream())
      {
        png.Save(stream);
        Console.WriteLine(Convert.ToBase64String(stream.ToArray()));
      }
      long deadline = LanSync.Now + 900000, sendAt = 0;
      bool sent = false;
      int previous = -1;
      var stop = Task.Run(Console.ReadLine);
      while (LanSync.Now < deadline && !stop.IsCompleted)
      {
        if (!sync.Paired && sync.Code == null) break;
        int received = await data.Run(db => db.Find(new ClipQuery { Source = "手机" })
          .Sum(row => row.Text == "TieU1" ? 1 : row.Text == "TieU2" ? 2 : row.Text == "TieU4" ? 4 : 0));
        if (!sent && (received & 2) != 0 && sync.Online)
        {
          if (sendAt == 0) sendAt = LanSync.Now + 8000;
          else if (LanSync.Now >= sendAt)
          {
            await data.Execute(db => db.RecordSyncedText("TieU3", "Sample", LanSync.Now));
            sent = true;
          }
        }
        int state = received | (sync.Paired ? 8 : 0) | (sync.Online ? 16 : 0) | (sent ? 32 : 0);
        if (state != previous) Console.WriteLine(state);
        previous = state;
        await Task.Delay(450);
      }
    }
    finally { await sync.ForgetAsync(); }
  }
}
