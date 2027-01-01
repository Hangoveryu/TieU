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

internal static partial class Program
{
  private static int _checks;
  private static string _lab = "";
  private static readonly byte[] Icon = File.ReadAllBytes("assets/tieu-2/icon-256.png");
  // Hand-built 1x1 APNG. A red default frame, a blue second frame and an unrelated tEXt chunk.
  private static readonly byte[] Animated = Convert.FromBase64String(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAAG3RFWHRDb21tZW50AFNZTlRIRVRJQy1URVNULU9OTFnfN8cz" +
    "AAAACGFjVEwAAAACAAAAAPONk3AAAAAaZmNUTAAAAAAAAAABAAAAAQAAAAAAAAAAAAEACgAAWn8w0AAAAA1JREFUeJxj+M/A8B8ABQAB" +
    "/4mZPR0AAAAaZmNUTAAAAAEAAAABAAAAAQAAAAAAAAAAAAEACgAAwQzaBAAAABFmZEFUAAAAAnicY2Bg+P8fAAMCAf/1e6XXAAAAAElFTkSuQmCC");

  [STAThread]
  private static int Main(string[] args)
  {
    try
    {
      PureTests();
      ImageFileCodecTests();
      ImageFileDropTests();
      if (args.SequenceEqual(new[] { "--private" }))
      {
        AssertPrivate();
        LocalFileTests();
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

  private static void CheckSafePng(byte[] png)
  {
    int pos = 8;
    while (pos <= png.Length - 12)
    {
      int size = png[pos] << 24 | png[pos + 1] << 16 | png[pos + 2] << 8 | png[pos + 3];
      string type = Encoding.ASCII.GetString(png, pos + 4, 4);
      Check(size >= 0 && size <= png.Length - pos - 12, "chunk boundary");
      Check(type is "IHDR" or "PLTE" or "IDAT" or "tRNS" or "IEND", "unexpected export chunk");
      pos += size + 12;
      if (type == "IEND") { Check(pos == png.Length, "no trailing content"); return; }
    }
    throw new Exception("Missing IEND");
  }

  private static void ImageSafety()
  {
    var archive = ImageCodec.FromPng(Animated);
    Check(archive.Png.SequenceEqual(Animated), "preserve original archive checksum");
    var live = ImageCodec.FromClipboardPng(Animated);
    var exported = ImageCodec.ForClipboard(Animated.Concat(new byte[] { 1, 2, 3 }).ToArray(), out var frame);
    foreach (var png in new[] { live.Png, live.Thumbnail, archive.Thumbnail, exported })
    {
      CheckSafePng(png);
      Check(Pixels(ImageCodec.Decode(png)).SequenceEqual(new byte[] { 0, 0, 255, 255 }), "visible frame only");
    }
    Check(frame.IsFrozen && Pixels(frame).SequenceEqual(Pixels(ImageCodec.Decode(exported))), "shared visible pixels");
    var safeIcon = ImageCodec.ForClipboard(Icon);
    CheckSafePng(safeIcon);
    Check(Pixels(ImageCodec.Decode(safeIcon)).SequenceEqual(Pixels(ImageCodec.Decode(Icon))), "static pixels");
    var badText = (byte[])Animated.Clone();
    badText[42] ^= 1;
    Invalid(() => ImageCodec.FromPng(badText), "ancillary CRC");
    Invalid(() => ImageCodec.ForClipboard(badText), "no republishing malformed metadata");
    Invalid(() => ImageCodec.CheckDimensions(16385, 1), "one long side");

    // Two ARGB1555 pixels. Transparent blue must not become visible in a white-background DIB.
    var color = new byte[60];
    using (var w = new BinaryWriter(new MemoryStream(color)))
    {
      w.Write(56); w.Write(2); w.Write(-1); w.Write((short)1); w.Write((short)16); w.Write(3);
      w.BaseStream.Position = 40;
      w.Write(0x7c00); w.Write(0x3e0); w.Write(0x1f); w.Write(0x8000);
      w.Write((ushort)0x001f); w.Write((ushort)0xfc00);
    }
    Check(Pixels(BitmapInterop.Decode(color)).SequenceEqual(new byte[] { 255, 0, 0, 0, 0, 0, 255, 255 }),
      "one-bit alpha");
    color[52] = 1;
    Invalid(() => BitmapInterop.Decode(color), "overlapping alpha mask");
    color[52] = color[53] = 0;
    color[16] = 6;
    Invalid(() => BitmapInterop.Decode(color), "missing required alpha mask");
    var indexed = new byte[52];
    Buffer.BlockCopy(SampleDib(2, -1, 1), 0, indexed, 0, 40);
    indexed[40] = 32;
    indexed[45] = 49;
    indexed[48] = 0x40;
    Check(Pixels(BitmapInterop.Decode(indexed)).SequenceEqual(new byte[] { 32, 0, 0, 255, 0, 49, 0, 255 }),
      "packed one-bit palette");
    indexed[32] = 3;
    Invalid(() => BitmapInterop.Decode(indexed), "palette too large");

    // The last block is partial. Test both scanline orders and BMP padding across boundaries.
    const int width = 1025, height = 513;
    int stride = (width * 3 + 3) & ~3;
    foreach (int signedHeight in new[] { height, -height })
    {
      var large = SampleDib(width, signedHeight, 24);
      for (int y = 0; y < height; y++)
      {
        int row = 40 + (signedHeight > 0 ? height - 1 - y : y) * stride;
        large[row] = (byte)y;
        large[row + width * 3 - 1] = (byte)(y / 256);
      }
      var encoded = ImageCodec.FromDib(large);
      var decoded = ImageCodec.Decode(encoded.Png);
      var pixels = Pixels(decoded);
      Check(decoded.IsFrozen && Enumerable.Range(0, height).All(y =>
        pixels[y * width * 4] == (byte)y && pixels[(y + 1) * width * 4 - 2] == (byte)(y / 256)),
        "large image row order and padding");
    }
  }

  private static void PureTests()
  {
    var policy = new CapturePolicy(excluded: "clip-app.exe,APP2； App3,app2");
    Check(CapturePolicy.ParseExclusions("A.exe; a, B").Length == 2, "unique names");
    Invalid(() => CapturePolicy.ParseExclusions(@"C:\app.exe"), "path");
    Invalid(() => CapturePolicy.ParseExclusions("*.exe"), "wildcard");
    Check(policy.Blocks("APP2", "") && policy.Blocks("other", "app3"), "exclude either owner");
    Check(policy.Blocks("BITWARDEN", "editor") && policy.Blocks("editor", "KeePassXC"), "default secrets");
    Check(!policy.Blocks("editor", "") && policy.Blocks("", "") && policy.Blocks("", "editor"),
      "unknown with exclusions");
    Check(new CapturePolicy(paused: true).Blocks("editor", "editor"), "pause");
    foreach (var text in new[] { " 123456 ", "验证码 3421", "密 码\n一次性密码 1234", "your OTP code is 090000",
      "验证码：\r\n123456", "一次性密码\nABC 0900", "短信校验码：\u2028123456",
      "{\"password\": \"lab-value\"}", "{ 'api_key' : 'demo' }", "\"accessToken\":\"demo\"",
      "Authorization:Bearer test.value_00000", "Authorization: Basic dGVzdDpteS1kZW1v",
      "X-API-KEY: sample", "Authorization:Bearer demo", "token_type=Bearer&access_token=sample",
      "token: sample", "https://example.invalid/path?token=sample",
      "API_TOKEN = demo", "otp =\n4210", "登录代码 493001", "安全码： 123 456",
      "password = example", "-----BEGIN RSA PRIVATE KEY-----\n...", "ghp_00000000000000000000" })
      Check(policy.IsSensitive(text), "protected sample");
    foreach (var text in new[] { "2026", "1234", "2026-12-17", "请勿告诉他人密码", "Keep my 345678 characters",
      "密码是什么？", "输入安全码后继续", "A short note about OAuth authorization", "登录代码示例",
      "Content-Type: text/plain", "代码：\n123456", "图书编号 123 456", "SOME_NORMAL_VALUE = example" })
      Check(!policy.IsSensitive(text), "normal sample");
    Check(!new CapturePolicy(protectSecrets: false).IsSensitive("123456"), "opt out heuristics");
    foreach (var text in new[] { " 1234\n", "１２３４５６７８", "登录验证码：\r\n123456 请勿转发", "OTP 123-456",
      "123456 是你的验证码", "123456 is your verification code", "123-456", "123 456" })
      Check(!CapturePolicy.MatchesKind(text, false) && CapturePolicy.MatchesKind(text, true),
        "only explicitly marked incoming codes may pass");
    foreach (var text in new[] { "验证码 123456\n密码：示例", "OTP 123456 + API_key:sample",
      "验证码：123456 tieu://pair/1/demo", "密码=示例\n验证码 123456", "one-time password: 654321",
      "授权码 OTP 123456\nAuthorization: Bearer sample", "验证码 3456\n-----BEGIN EC PRIVATE KEY-----" })
      Check(!CapturePolicy.MatchesKind(text, false) && !CapturePolicy.MatchesKind(text, true),
        "a code must not make other credentials shareable");
    Check(!CapturePolicy.MatchesKind("ordinary text", true), "code flag is not blanket permission");
    const string original = "  \r\n中文\t😊  ";
    Check(ClipboardMonitor.ReadText(Encoding.Unicode.GetBytes(original + "\0padding")) == original, "unicode bounds");
    Check(ClipboardMonitor.ReadText(new byte[] { 0 }) == null, "no terminator");
    Check(ClipboardMonitor.ReadText(new byte[] { 0, 0 }) == string.Empty, "valid empty caption");
    Check(ClipboardMonitor.ReadText(new byte[] { 65, 0 }) == null, "unterminated caption stays unreadable");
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
    ImageSafety();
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
    await Step("cloud");
    await Step("ignore");
    await Step("private_image");
    await Task.Delay(150);
    Check(seen.Count == 2, "privacy markers for text and image");
    monitor.Configure(new CapturePolicy(excluded: seen.First().Source));
    await Step("excluded");
    await Step("excluded_delayed");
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
    Check(await ClipboardWriter.WriteTextAsync(hwnd, "stale selection", () => true, original - 1) == 0 &&
      original == GetClipboardSequenceNumber(), "copy happened while selected record was loading");
    Check(await ClipboardWriter.WriteTextAsync(hwnd, "cancelled", () => false) == 0 &&
      original == GetClipboardSequenceNumber(), "cancelled write");
    int guard = 0;
    Check(await ClipboardWriter.WriteTextAsync(hwnd, "cancelled", () => ++guard < 3) == 0 &&
      original == GetClipboardSequenceNumber(), "cancelled just before empty");
    foreach (var action in new[] { "cancel", "timeout" })
    {
      await Step(action + "_hold");
      using var permit = new ClipboardRequest(action == "cancel" ? 1500 : 60);
      int checks = 0;
      var prepared = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
      bool Current()
      {
        if (++checks == 3) prepared.TrySetResult(true);
        return true; // Deliberately permissive. The writer must also check its own time and cancellation.
      }
      var waiting = ClipboardWriter.WriteTextAsync(hwnd, "only private data", Current, original, permit);
      Check(await Task.WhenAny(prepared.Task, waiting, Task.Delay(1000)) == prepared.Task, "writer retry armed");
      if (action == "cancel") permit.Cancel();
      else await Task.Delay(85);
      await Step(action + "_release");
      Check(await waiting == 0 && !permit.Active && GetClipboardSequenceNumber() == original,
        "worker did not publish after " + action);
    }
    await Step("hold");
    var expiredWrite = ClipboardWriter.WriteTextAsync(hwnd, "cancelled", () => true);
    await Step("race");
    Check(await expiredWrite == 0 && GetClipboardSequenceNumber() != original, "another owner wins the write race");
    await Task.Delay(150);
    Check(seen.Count == 25, "race marker excluded");
    uint newText = await ClipboardWriter.WriteTextAsync(hwnd, " \r\n原样 🙂 ", () => true);
    IntPtr writerOwner = await ClipboardWriter.GetOwnerAsync();
    Check(writerOwner != IntPtr.Zero && writerOwner != hwnd && GetClipboardOwner() == writerOwner, "writer owns text");
    Log($"Writer pre={original} written={newText} current={GetClipboardSequenceNumber()} ownerAsExpected={GetClipboardOwner() == writerOwner}");
    Check(newText != 0 && newText == GetClipboardSequenceNumber(), "own sequence");
    await Step("check_text");
    uint newImage = await ClipboardWriter.WriteImageAsync(hwnd, Icon, () => true);
    Check(newImage != 0 && newImage == GetClipboardSequenceNumber(), "own PNG sequence");
    Check(GetClipboardOwner() == writerOwner, "stable writer window");
    await Step("check_image");
    await Task.Delay(160);
    Check(seen.Count == 25, "ignore own writes");
    await Expect("after", 26);
    Check(seen.Last().Image?.Width == 256, "external repeat after own write");
    await Step("sensitive_png");
    await Step("sensitive_dib");
    await Step("sensitive_delayed");
    await Step("verify_delayed");
    await Task.Delay(140);
    Check(seen.Count == 26, "mixed secret contents suppressed before requesting pixels");
    await Expect("mixed_regular", 27);
    Check(seen.Last().Image?.Width == 321, "ordinary mixed copy keeps image priority");
    monitor.Configure(new CapturePolicy(captureImages: false));
    await Expect("mixed_no_png", 28);
    await Expect("mixed_no_dib", 29);
    Check(seen.Skip(27).All(item => item.Text == "regular" && item.Image == null), "mixed plain text fallback");
    monitor.Configure(new CapturePolicy(protectSecrets: false));
    await Expect("mixed_opt_in", 30);
    Check(seen.Last().Image?.Width == 321, "disabled secret heuristic");
    await Step("optout_even_unprotected");
    await Task.Delay(140);
    Check(seen.Count == 30, "opt-out markers cannot be disabled");
    monitor.Configure(new CapturePolicy());
    await Expect("files_dib", 31);
    Check(seen.Last().Image is { Width: 321, Height: 137 } && seen.Last().Text == null,
      "a file list must not suppress the accompanying bitmap");
    Check(Pixels(ImageCodec.Decode(seen.Last().Image!.Png)).Take(4).SequenceEqual(new byte[] { 51, 77, 106, 255 }),
      "pixels from the bitmap, not a file icon");
    await Expect("files_png", 32);
    Check(seen.Last().Image?.Png.SequenceEqual(Icon) == true && seen.Last().Text == null,
      "keep the PNG without recording the file name");
    await Expect("empty_caption", 33);
    Check(seen.Last().Image?.Png.SequenceEqual(Icon) == true, "a valid empty caption permits the image");
    foreach (var name in new[] { "empty_text", "files_only", "files_text", "files_move", "files_copy_move",
      "files_private", "files_history", "files_ignored", "files_secret" })
      await Step(name);
    await Task.Delay(140);
    Check(seen.Count == 33, "no text fallback, move, opt-out or protected image");
    monitor.Configure(new CapturePolicy(captureImages: false));
    await Step("files_disabled");
    await Task.Delay(140);
    Check(seen.Count == 33, "disabled images never turn a file list into a text record");
    monitor.Configure(new CapturePolicy(excluded: seen.First().Source));
    await Step("files_excluded");
    await Task.Delay(140);
    Check(seen.Count == 33, "excluded image owner stays blocked");
    monitor.Configure(new CapturePolicy());
    await Expect("deferred_files", 34);
    await Expect("deferred_image", 35);
    await Step("verify_requests");
    Check(seen.Skip(33).All(item => item.Image?.Png.SequenceEqual(Icon) == true && item.Text == null),
      "deferred file list stays unread, deferred image captured once");
    await Expect("shell_image", 36);
    Check(seen.Last().Image?.Png.SequenceEqual(Icon) == true && seen.Last().Text == null,
      "Windows Shell file copy must save the picture, not its name");
    await Step("shell_verify");
    await Expect("local_batch", 39);
    Check(seen.Skip(36).Select(x => x.Image?.Width ?? 0).SequenceEqual(new[] { 80, 81, 82 }),
      "JPEG, BMP and GIF each captured once");
    await Expect("local_chat", 40);
    Check(seen.Last().Image?.Png.SequenceEqual(Icon) == true && seen.Last().Text == null,
      "image-only file list with a caption and no shell preference");
    foreach (var name in new[] { "local_mixed", "local_excess", "local_cut", "local_private", "local_optout", "local_secret" })
      await Step(name);
    await Task.Delay(130);
    Check(seen.Count == 40, "mixed files, oversized batches, cuts and protected content skipped");
    int seenIndex = 0;
    foreach (var policy in new[] { new CapturePolicy(captureImageFiles: false), new CapturePolicy(captureImages: false),
      new CapturePolicy(excluded: seen.First().Source), new CapturePolicy(paused: true) })
    {
      monitor.Configure(policy);
      await Step("local_blocked_" + seenIndex);
      await Step("local_delayed_" + seenIndex++);
      await Task.Delay(100);
      Check(seen.Count == 40, "disabled file capture must not save a file or associated text");
    }
    await Step("local_verify");
    monitor.Configure(new CapturePolicy(captureImageFiles: false));
    await Expect("local_disabled_image", 41);
    Check(seen.Last().Image?.Width == 321, "file opt-out leaves embedded pictures enabled");
    monitor.Configure(new CapturePolicy());
    await Expect("local_partial", 42);
    Check(seen.Last().Image?.Png.SequenceEqual(Icon) == true && seen.Last().Text == null,
      "valid picture after corrupt, oversized and missing files");
    Check(errors.TryDequeue(out var bad) && bad == CaptureIssue.BadFormat &&
      errors.TryDequeue(out var large) && large == CaptureIssue.TooLarge, "per-file error categories");
    await Expect("local_path_text", 43);
    Check(seen.Last().Image == null && seen.Last().Text == Path.Combine(_lab, "合成 图片.PNG"),
      "a plain text path remains text");
    Check(await ClipboardWriter.WriteImageAsync(hwnd, Animated, () => true) != 0, "publish safe static frame");
    await Step("check_animation");
    await Step("slow_owner");
    var watch = Stopwatch.StartNew();
    long heartbeat = -1;
    var tick = Dispatcher.CurrentDispatcher.InvokeAsync(() => heartbeat = watch.ElapsedMilliseconds);
    var slow = ClipboardWriter.WriteTextAsync(hwnd, "stale", () => watch.ElapsedMilliseconds < 350);
    await tick.Task;
    Check(await slow == 0 && watch.ElapsedMilliseconds >= 450, "late clipboard write cannot trigger paste");
    Check(heartbeat >= 0 && heartbeat < 350, "delayed owner must not block UI");
    await Step("verify_slow");
    Log($"Slow previous owner elapsed={watch.ElapsedMilliseconds} ms UI heartbeat={heartbeat} ms");
    Check(errors.IsEmpty, "unexpected monitor error " + string.Join(",", errors));
    monitor.Dispose();
    await Step("after_close");
    await Task.Delay(140);
    Check(seen.Count == 43, "stopped");
    Log("Private delivery: 20/20 ordered, image/text/markers/pause/close passed.");
  }
}
