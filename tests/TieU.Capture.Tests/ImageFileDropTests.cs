using System;
using System.IO;
using System.Linq;
using System.Text;
using TieU.Capture;

namespace TieU.Capture.Tests;

internal static partial class Program
{
  private static void ImageFileDropTests()
  {
    byte[] Drop(params string[] names)
    {
      var header = new byte[20];
      header[0] = 20;
      header[16] = 1;
      return header.Concat(Encoding.Unicode.GetBytes(string.Join("\0", names) + "\0\0")).ToArray();
    }
    var valid = new[] { @"D:\文件夹\图片 副本.PNG", @"c:\test.jpg", @"E:\a.BmP", @"D:\b.gif",
      @"E:\abc.jpeg", @"E:\abc.jfif", @"D:\🎨.png", @"D:\8.png", @"D:\9.png", @"D:\10.png" };
    Check(ImageFileDrop.Parse(Drop(valid)).SequenceEqual(valid), "wide drop order and supported types");
    Check(ImageFileDrop.Parse(Drop(valid.Append(valid[0]).ToArray())).Length == 0, "file count limit");
    foreach (var name in new[] { @"\\server\share\a.jpg", @"\\?\D:\a.png", @"\\.\x.png", @"D:relative.jpg",
      @"D:/a.png", @"D:\..\a.png", @"D:\.\a.png", @"D:\a:stream.png", @"D:\a\\b.png", @"D:\a.\b.png",
      @"D:\NUL.jpg", @"D:\com1.png", @"D:\CON .jpg", @"D:\a*1.png", @"D:\file.txt", @"D:\dir.png\file",
      "D:\\tab\t.png", @"D:\" + new string('x', 256) + ".png" })
      Check(ImageFileDrop.Parse(Drop(valid[0], name)).Length == 0, "reject entire unsafe or mixed file list");
    var bytes = Drop(valid[0]);
    Check(ImageFileDrop.Parse(bytes.Take(bytes.Length - 2).ToArray()).Length == 0, "missing second terminator");
    Check(ImageFileDrop.Parse(bytes.Take(19).ToArray()).Length == 0, "short file header");
    bytes[16] = 0;
    Check(ImageFileDrop.Parse(bytes).Length == 0, "no ambiguous legacy encoding");
    bytes[16] = 1;
    foreach (byte offset in new byte[] { 0, 18, 21, 250 })
    {
      bytes[0] = offset;
      Check(ImageFileDrop.Parse(bytes).Length == 0, "invalid file offset");
    }
    bytes[0] = 20;
    bytes[27] = 0xd8;
    Check(ImageFileDrop.Parse(bytes).Length == 0, "invalid UTF16 file name");
  }

  private static void LocalFileTests()
  {
    byte[]? Read(string name) => LocalImageFile.Read(Path.Combine(_lab, name));
    Check(Read("合成 图片.PNG")?.SequenceEqual(Icon) == true, "local image handle read");
    foreach (var name in new[] { "missing.jpg", "folder.png", "hardlink.png", "link.png", @"junction\inside.png" })
      Check(Read(name) == null, "do not read missing, directory or linked images");
    bool limited = false;
    try { Read("huge.png"); }
    catch (ImageCodec.ImageLimitException) { limited = true; }
    Check(limited, "file byte cap before decoding");
  }
}
