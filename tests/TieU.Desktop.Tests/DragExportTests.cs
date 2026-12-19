using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using TieU.Capture;
using TieU.Desktop.Services;
using TieU.Storage;
using Ole = System.Runtime.InteropServices.ComTypes;

namespace TieU.Desktop.Tests;

internal static partial class Program
{
  [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr block);
  [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr block);
  [DllImport("kernel32.dll")] private static extern UIntPtr GlobalSize(IntPtr block);
  [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref Ole.STGMEDIUM medium);

  private static Ole.FORMATETC DragFormat(string format) => new()
  {
    cfFormat = unchecked((short)DataFormats.GetDataFormat(format).Id),
    dwAspect = Ole.DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = Ole.TYMED.TYMED_HGLOBAL
  };

  // Exercise the native transfer contract, not the managed object returned by WPF GetData(string).
  private static byte[] ReadDragBlock(Ole.IDataObject data, string format)
  {
    var request = DragFormat(format);
    Check(data.QueryGetData(ref request) == 0, "OLE format unavailable " + format);
    data.GetData(ref request, out var medium);
    try
    {
      Check(medium.tymed == Ole.TYMED.TYMED_HGLOBAL && medium.unionmember != IntPtr.Zero, "OLE handle " + format);
      ulong size = GlobalSize(medium.unionmember).ToUInt64();
      Check(size is > 0 and <= 1024 * 1024, "unexpected synthetic OLE block size " + format);
      var bytes = new byte[(int)size];
      IntPtr p = GlobalLock(medium.unionmember);
      Check(p != IntPtr.Zero, "OLE lock " + format);
      try { Marshal.Copy(p, bytes, 0, bytes.Length); }
      finally { GlobalUnlock(medium.unionmember); }
      return bytes;
    }
    finally { ReleaseStgMedium(ref medium); }
  }

  private static void CheckDragFormats(Ole.IDataObject data, params string[] expected)
  {
    var allowed = expected.Select(name => DragFormat(name).cfFormat).ToList();
    var formats = data.EnumFormatEtc(Ole.DATADIR.DATADIR_GET);
    var next = new Ole.FORMATETC[1];
    while (formats.Next(1, next, new int[1]) == 0)
    {
      if (next[0].ptd != IntPtr.Zero) Marshal.FreeCoTaskMem(next[0].ptd);
      Check(allowed.Remove(next[0].cfFormat), "unexpected advertised drag format " + next[0].cfFormat);
    }
    Check(allowed.Count == 0, "missing native drag format");
    var drop = DragFormat(DataFormats.FileDrop);
    Check(data.QueryGetData(ref drop) != 0, "drag must not expose file paths");
  }

  private static void CheckDragPixels(byte[] png, byte[] exported, byte[] dib)
  {
    byte[] Pixels(byte[] bytes)
    {
      var bitmap = ImageCodec.Decode(bytes);
      Check(bitmap.Format == PixelFormats.Bgra32, "BGRA fixture");
      int stride = bitmap.PixelWidth * 4;
      var result = new byte[bitmap.PixelHeight * stride];
      bitmap.CopyPixels(result, stride, 0);
      return result;
    }
    var original = Pixels(png);
    Check(Pixels(exported).SequenceEqual(original), "OLE PNG pixels and alpha");
    // CF_DIB is opaque. BI_RGB receivers ignore alpha, so transparency must already be over white.
    for (int i = 0; i < original.Length; i += 4)
    {
      int alpha = original[i + 3];
      for (int c = i; c < i + 3; ++c) original[c] = (byte)((original[c] * alpha + 255 * (255 - alpha) + 127) / 255);
      original[i + 3] = 255;
    }
    Check(Pixels(ImageCodec.FromDib(dib).Png).SequenceEqual(original), "OLE DIB rows and white background");
  }

  private static async Task DragExportTests(MainWindow panel, HistorySession session)
  {
    var items = await session.Data.Run(db => db.Find(new ClipQuery()).Select(row =>
    {
      // The synthetic source has a private annotation. Restore its old value before testing the transfer.
      db.SetNote(row.Id, "仅供本地检索");
      try { return db.Get(row.Id)!; }
      finally { db.SetNote(row.Id, row.Note); }
    }).ToArray());
    Check(items.Any(x => x.Pinned) && items.Any(x => x.Kind == ClipKind.Image) &&
      items.Any(x => x.Kind == ClipKind.Link) && items.Any(x => x.Text?.Contains("😀") == true), "drag samples");
    uint before = ClipboardWriter.CurrentSequence;
    int selection = panel.History.SelectedIndex;
    var files = Directory.GetFiles(Folder, "*", SearchOption.AllDirectories);
    foreach (var item in items)
    {
      Check(item.Note == "仅供本地检索", "drag note fixture");
      var data = (Ole.IDataObject)(await MainWindow.DragDataAsync(item) ?? throw new InvalidOperationException("no drag data"));
      if (item.Text is { } text)
      {
        CheckDragFormats(data, DataFormats.UnicodeText);
        byte[] expected = Encoding.Unicode.GetBytes(text + "\0");
        for (int pass = 0; pass < 2; pass++)
        {
          byte[] block = ReadDragBlock(data, DataFormats.UnicodeText);
          Check(block.Take(expected.Length).SequenceEqual(expected) && block.Skip(expected.Length).All(b => b == 0),
            "OLE sends original Unicode text without note or source");
        }
      }
      else
      {
        CheckDragFormats(data, "PNG", DataFormats.Dib);
        for (int pass = 0; pass < 2; pass++)
          CheckDragPixels(item.Png!, ReadDragBlock(data, "PNG"), ReadDragBlock(data, DataFormats.Dib));
      }
    }
    Check(!Directory.GetFiles(Folder, "*", SearchOption.AllDirectories).Except(files).Any(), "no new drag files in profile");
    Check(panel.IsVisible && panel.History.SelectedIndex == selection && ClipboardWriter.CurrentSequence == before,
      "preparing and reading OLE data leaves selection and clipboard untouched");
    Log.WriteLine("PASS native OLE Unicode, PNG and DIB readback, no paths, notes or clipboard change");
  }
}
