using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using TieU.Capture;
using static TieU.Capture.ClipboardNative;

namespace TieU.Capture.Tests;

internal static class Program
{
  private static int _checks;
  private static string _lab = "";
  private static readonly byte[] Icon = File.ReadAllBytes("assets/icon.png");

  [STAThread]
  private static int Main(string[] args)
  {
    try
    {
      PureTests();
      if (args.SequenceEqual(new[] { "--private" }))
      {
        AssertPrivate();
        using var writer = new HwndSource(new HwndSourceParameters("Test Writer")
        {
          ParentWindow = new IntPtr(-3), WindowStyle = 0
        });
        var frame = new DispatcherFrame();
        Task? scenario = null;
        Dispatcher.CurrentDispatcher.BeginInvoke(new Action(async () =>
        {
          scenario = IsolatedTests(writer.Handle);
          try { await scenario; } catch { /* Re-throw after the message pump returns. */ }
          finally { frame.Continue = false; }
        }));
        Dispatcher.PushFrame(frame);
        scenario!.GetAwaiter().GetResult();
      }
      else if (args.Length != 0) throw new ArgumentException("Run through tools/windows-lab/clipboard.py");
      Log($"PASS {_checks} assertions");
      return 0;
    }
    catch (Exception e)
    {
      Log("FAIL " + e);
      return 1;
    }
  }

  private static void Log(string message)
  {
    if (_lab.Length == 0) Console.WriteLine(message);
    else File.AppendAllText(Path.Combine(_lab, "log.txt"), message + Environment.NewLine);
  }

  private static void Check(bool pass, string name)
  {
    if (!pass) throw new Exception(name);
    _checks++;
  }

  private static void Invalid(Action action, string name)
  {
    try { action(); }
    catch (Exception e) when (e is IOException or InvalidDataException or ArgumentException or FormatException)
    { _checks++; return; }
    throw new Exception("Not rejected: " + name);
  }

  private static byte[] SampleDib(int width, int height, int depth)
  {
    int stride = ((width * depth + 31) / 32) * 4;
    var data = new byte[40 + stride * Math.Abs(height)];
    using var writer = new BinaryWriter(new MemoryStream(data));
    writer.Write(40);
    writer.Write(width);
    writer.Write(height);
    writer.Write((short)1);
    writer.Write((short)depth);
    writer.Write(0);
    writer.Write(stride * Math.Abs(height));
    return data;
  }

  private static byte[] Pixels(BitmapSource bitmap)
  {
    var data = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
    bitmap.CopyPixels(data, bitmap.PixelWidth * 4, 0);
    return data;
  }

  private static void PureTests()
  {
    var policy = new CapturePolicy(excluded: "clip-app.exe,APP2； App3,app2");
    Check(CapturePolicy.ParseExclusions("A.exe; a, B").Length == 2, "unique names");
    Invalid(() => CapturePolicy.ParseExclusions(@"C:\app.exe"), "path");
    Invalid(() => CapturePolicy.ParseExclusions("*.exe"), "wildcard");
    Check(policy.Blocks("APP2", "") && policy.Blocks("other", "app3"), "exclude either owner");
    Check(policy.Blocks("BITWARDEN", "editor") && policy.Blocks("editor", "KeePassXC"), "default secrets");
    Check(!policy.Blocks("editor", "") && policy.Blocks("", ""), "unknown with exclusions");
    Check(new CapturePolicy(paused: true).Blocks("editor", "editor"), "pause");
    foreach (var text in new[] { " 123456 ", "验证码 3421", "密 码\n一次性密码 1234", "your OTP code is 090000",
      "password = example", "-----BEGIN RSA PRIVATE KEY-----\n...", "ghp_00000000000000000000" })
      Check(policy.IsSensitive(text), "protected sample");
    foreach (var text in new[] { "2026", "1234", "2026-12-17", "请勿告诉他人密码", "Keep my 345678 characters" })
      Check(!policy.IsSensitive(text), "normal sample");
    Check(!new CapturePolicy(protectSecrets: false).IsSensitive("123456"), "opt out heuristics");
    const string original = "  \r\n中文\t😊  ";
    Check(ClipboardMonitor.ReadText(Encoding.Unicode.GetBytes(original + "\0padding")) == original, "unicode bounds");
    Check(ClipboardMonitor.ReadText(new byte[] { 0 }) == null, "no terminator");
    Invalid(() => ClipboardMonitor.ReadText(new byte[] { 0, 0xd8, 0, 0 }), "bad surrogate");
    var image = ImageCodec.FromPng(Icon);
    Check(image.Width == 256 && image.Height == 256 && image.Png.SequenceEqual(Icon), "preserve PNG");
    var thumb = ImageCodec.Decode(image.Thumbnail);
    Check(thumb.PixelWidth == 192 && thumb.PixelHeight == 192 && thumb.IsFrozen, "bounded thumb");
    Check(ImageCodec.FromPng(Icon.Concat(new byte[9]).ToArray()).Png.Length == Icon.Length, "ignore padding");
    var damaged = (byte[])Icon.Clone();
    damaged[28] ^= 1;
    Invalid(() => ImageCodec.FromPng(damaged), "PNG checksum");
    Invalid(() => ImageCodec.FromPng(Icon.Take(Icon.Length - 1).ToArray()), "truncated PNG");
    Invalid(() => ImageCodec.FromPng(new byte[40]), "no PNG signature");
    Invalid(() => ImageCodec.CheckDimensions(16384, 16384), "too many pixels");
    Invalid(() => ImageCodec.FromDib(new byte[124]), "empty DIB");
    var bad = SampleDib(4, 5, 32);
    bad[7] = 0x7f;
    Invalid(() => ImageCodec.FromDib(bad), "DIB overflow");
    var dib = SampleDib(3, 2, 24);
    dib[40] = 125;
    dib[53] = 221;
    var roundTrip = ImageCodec.FromDib(dib);
    var bytes = Pixels(ImageCodec.Decode(roundTrip.Png));
    Check(bytes[1] == 221 && bytes[12] == 125 && bytes[3] == 255, "bottom-up padding");
    var top = SampleDib(2, -2, 32);
    top[41] = 45;
    var direct = BitmapInterop.Decode(top);
    Check(Pixels(direct)[1] == 45 && Pixels(direct)[3] == 255, "top-down reserved alpha");
    Check(Pixels(BitmapInterop.Decode(BitmapInterop.Encode(direct))).SequenceEqual(Pixels(direct)), "DIB round trip");
    var alpha = new byte[] { 18, 52, 86, 128, 0, 0, 0, 0 };
    var png = ImageCodec.Encode(ImageCodec.CreatePixels(2, 1, alpha));
    Check(Pixels(ImageCodec.Decode(png)).SequenceEqual(alpha), "straight alpha preserved");
    var legacy = Pixels(BitmapInterop.Decode(BitmapInterop.Encode(ImageCodec.Decode(png))));
    Check(legacy[4] == 255 && legacy[7] == 255 && legacy[2] == 170, "transparent on white");
    Check(ImageCodec.FromDib(SampleDib(1, 4096, 24)).Width == 1, "extreme aspect ratio");
    var r = new Random(17);
    for (int i = 0; i < 512; i++)
    {
      var random = new byte[r.Next(1, 512)];
      r.NextBytes(random);
      if (i % 2 == 0) random[0] = 40;
      Invalid(() => ImageCodec.FromDib(random), "random header");
    }
  }

  [DllImport("user32.dll")] private static extern IntPtr GetProcessWindowStation();
  [DllImport("user32.dll", CharSet = CharSet.Unicode)]
  private static extern bool GetUserObjectInformation(IntPtr obj, int index, StringBuilder text, int size, out int needed);

  private static void AssertPrivate()
  {
    var name = new StringBuilder(128);
    string expected = (Environment.GetEnvironmentVariable("TIEU_DESKTOP") ?? "").Split('\\')[0];
    if (!GetUserObjectInformation(GetProcessWindowStation(), 2, name, 256, out _) ||
        name.ToString() != expected || !expected.StartsWith("TieULab-", StringComparison.Ordinal) ||
        !Guid.TryParseExact(expected.Substring(8), "N", out _)) throw new Exception("Private station required");
    _lab = Path.Combine(Environment.CurrentDirectory, "out", "lab", expected + "-exchange");
    if (!Directory.Exists(_lab)) throw new Exception("Missing test fixture");
  }

  private static async Task Step(string name)
  {
    string signal = Path.Combine(_lab, name);
    File.WriteAllBytes(signal + ".request", Array.Empty<byte>());
    var timer = Stopwatch.StartNew();
    while (!File.Exists(signal + ".done") && timer.ElapsedMilliseconds < 5000) await Task.Delay(10);
    Check(File.Exists(signal + ".done"), "sender timeout " + name);
  }

  private static async Task IsolatedTests(IntPtr hwnd)
  {
    var seen = new ConcurrentQueue<CapturedItem>();
    var errors = new ConcurrentQueue<CaptureIssue>();
    using var monitor = new ClipboardMonitor(new CapturePolicy(), item =>
    {
      seen.Enqueue(item);
      return Task.CompletedTask;
    }, errors.Enqueue);
    await monitor.StartAsync();
    async Task Expect(string name, int total)
    {
      await Step(name);
      var timer = Stopwatch.StartNew();
      while (seen.Count < total && timer.ElapsedMilliseconds < 2200) await Task.Delay(10);
      Check(seen.Count == total, $"{name} {seen.Count}/{total} {string.Join(",", errors)}");
    }

    await Task.Delay(200);
    Check(seen.IsEmpty, "no harvesting on startup");
    await Expect("unicode", 1);
    Check(seen.First().Text == " \t原文 😊\r\n ", "raw Unicode");
    Check(seen.First().Source.Length > 0, "owner");
    await Expect("duplicate", 2);
    Check(seen.First().CreatedAt < seen.Last().CreatedAt, "duplicate event");
    await Step("secret");
    await Step("private");
    await Step("history");
    await Step("ignore");
    await Step("private_image");
    await Task.Delay(150);
    Check(seen.Count == 2, "privacy markers for text and image");
    monitor.Configure(new CapturePolicy(excluded: seen.First().Source));
    await Step("excluded");
    await Task.Delay(150);
    Check(seen.Count == 2, "skip owner");
    monitor.Configure(new CapturePolicy(paused: true));
    await Step("pause");
    await Task.Delay(150);
    monitor.Configure(new CapturePolicy(rememberSource: false));
    await Task.Delay(200);
    Check(seen.Count == 2, "no replay after resume");
    await Expect("locked", 3);
    Check(seen.Last().Source == "" && seen.Last().Text == "released", "lock retry and source off");
    await Expect("dib", 4);
    Check(seen.Last().Image?.Width == 321 && seen.Last().Image?.Height == 137, "real DIB");
    await Expect("png", 5);
    Check(seen.Last().Image?.Png.SequenceEqual(Icon) == true, "registered PNG");
    await Expect("burst", 25);
    Check(seen.Skip(5).Select(v => v.Text).SequenceEqual(Enumerable.Range(0, 20).Select(i => "burst-" + i)),
      "ordered 20 copies");
    uint original = GetClipboardSequenceNumber();
    Check(await ClipboardWriter.WriteTextAsync(hwnd, "cancelled", () => false) == 0 &&
      original == GetClipboardSequenceNumber(), "cancelled write");
    int guard = 0;
    Check(await ClipboardWriter.WriteTextAsync(hwnd, "cancelled", () => ++guard < 3) == 0 &&
      original == GetClipboardSequenceNumber(), "cancelled just before empty");
    await Step("hold");
    var expiredWrite = ClipboardWriter.WriteTextAsync(hwnd, "cancelled", () => true);
    await Step("race");
    Check(await expiredWrite == 0 && GetClipboardSequenceNumber() != original, "another owner wins the write race");
    await Task.Delay(150);
    Check(seen.Count == 25, "race marker excluded");
    uint newText = await ClipboardWriter.WriteTextAsync(hwnd, " \r\n原样 🙂 ", () => true);
    Log($"Writer pre={original} written={newText} current={GetClipboardSequenceNumber()} ownerAsExpected={GetClipboardOwner() == hwnd}");
    Check(newText != 0 && newText == GetClipboardSequenceNumber(), "own sequence");
    await Step("check_text");
    uint newImage = await ClipboardWriter.WriteImageAsync(hwnd, Icon, () => true);
    Check(newImage != 0 && newImage == GetClipboardSequenceNumber(), "own PNG sequence");
    await Step("check_image");
    await Task.Delay(160);
    Check(seen.Count == 25, "ignore own writes");
    await Expect("after", 26);
    Check(seen.Last().Image?.Width == 256, "external repeat after own write");
    Check(errors.IsEmpty, "unexpected monitor error " + string.Join(",", errors));
    monitor.Dispose();
    await Step("after_close");
    await Task.Delay(140);
    Check(seen.Count == 26, "stopped");
    Log("Private delivery: 20/20 ordered, image/text/markers/pause/close passed.");
  }
}
