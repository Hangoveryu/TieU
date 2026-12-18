using Microsoft.Win32.SafeHandles;
using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace TieU.Capture;

internal static class LocalImageFile
{
  private const string VolumePrefix = @"\Device\HarddiskVolume";
  private const FileAttributes RecallOnOpen = (FileAttributes)0x40000;
  private const FileAttributes RecallOnDataAccess = (FileAttributes)0x400000;
  private const FileAttributes Excluded = FileAttributes.Directory | FileAttributes.Device |
    FileAttributes.ReparsePoint | FileAttributes.Offline | RecallOnOpen | RecallOnDataAccess;

  internal static byte[]? Read(string path)
  {
    // ImageFileDrop has checked the components. Resolve the drive once, without
    // opening the supplied path or following a network drive or SUBST mapping.
    if (string.IsNullOrEmpty(path) || path.Length < 4 || path[1] != ':' || path[2] != '\\') return null;
    var mapping = new StringBuilder(1024);
    if (QueryDosDeviceW(path.Substring(0, 2), mapping, mapping.Capacity) == 0) return null;
    string volume = mapping.ToString(); // first string is the current mapping
    if (!volume.StartsWith(VolumePrefix, StringComparison.Ordinal) || volume.Length == VolumePrefix.Length)
      return null;
    for (int i = VolumePrefix.Length; i < volume.Length; i++)
      if (volume[i] is < '0' or > '9') return null;
    string name = volume + path.Substring(2);
    if (name.Length > 32766) return null;

    // Cloud Files compatibility can hide reparse and offline attributes. Expose
    // placeholders only on this thread, and fail closed on older Windows.
    sbyte previous;
    try { previous = RtlSetThreadPlaceholderCompatibilityMode(2); }
    catch (EntryPointNotFoundException) { return null; }
    if (previous < 0) return null;
    try
    {
      using var file = Open(name);
      if (file == null || !GetFileInformationByHandle(file, out var info) ||
          (info.Attributes & Excluded) != 0 || info.Links != 1) return null;
      if (info.SizeHigh != 0 || info.SizeLow > ImageCodec.MaxPng) throw new ImageCodec.ImageLimitException();
      if (info.SizeLow == 0) return null;
      var bytes = new byte[info.SizeLow];
      return ReadFile(file, bytes, info.SizeLow, out uint count, IntPtr.Zero) && count == info.SizeLow
        ? bytes : null;
    }
    finally { RtlSetThreadPlaceholderCompatibilityMode(previous); }
  }

  private static SafeFileHandle? Open(string name)
  {
    IntPtr descriptor = Marshal.AllocHGlobal(Marshal.SizeOf<UnicodeString>());
    IntPtr buffer = IntPtr.Zero;
    try
    {
      buffer = Marshal.StringToHGlobalUni(name);
      Marshal.StructureToPtr(new UnicodeString
      {
        Length = (ushort)(name.Length * 2),
        MaximumLength = (ushort)((name.Length + 1) * 2),
        Buffer = buffer
      }, descriptor, false);

      // OPEN_REPARSE_POINT only protects the leaf. OBJ_DONT_REPARSE also
      // stops junctions and symlinks in parent directories during this open.
      var attributes = new ObjectAttributes
      {
        Length = Marshal.SizeOf<ObjectAttributes>(),
        ObjectName = descriptor,
        Attributes = 0x40 | 0x1000 // OBJ_CASE_INSENSITIVE | OBJ_DONT_REPARSE
      };
      const uint access = 1 | 0x80 | 0x100000; // READ_DATA | READ_ATTRIBUTES | SYNCHRONIZE
      const uint options = 0x20 | 0x40 | 0x200000 | 0x400000; // synchronous, non-directory, open reparse point, no recall
      int status = NtCreateFile(out var file, access, ref attributes, out _, IntPtr.Zero,
        0, FileShare.Read, 1 /* FILE_OPEN */, options, IntPtr.Zero, 0);
      if (status == 0) return file;
      file.Dispose();
      return null;
    }
    finally
    {
      Marshal.FreeHGlobal(buffer);
      Marshal.FreeHGlobal(descriptor);
    }
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct UnicodeString
  {
    public ushort Length, MaximumLength;
    public IntPtr Buffer;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct ObjectAttributes
  {
    public int Length;
    public IntPtr RootDirectory, ObjectName;
    public uint Attributes;
    public IntPtr SecurityDescriptor, SecurityQualityOfService;
  }

  [StructLayout(LayoutKind.Sequential)]
  private struct IoStatusBlock { public IntPtr Status, Information; }

  [StructLayout(LayoutKind.Sequential)]
  private struct FileInfoNative
  {
    public FileAttributes Attributes;
    public uint CreatedLow, CreatedHigh, AccessedLow, AccessedHigh, WrittenLow, WrittenHigh;
    public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
  }

  [DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
  private static extern uint QueryDosDeviceW(string drive, StringBuilder mapping, int capacity);

  [DllImport("ntdll.dll", ExactSpelling = true)]
  private static extern sbyte RtlSetThreadPlaceholderCompatibilityMode(sbyte mode);

  [DllImport("ntdll.dll", ExactSpelling = true)]
  private static extern int NtCreateFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes,
    out IoStatusBlock status, IntPtr allocationSize, uint fileAttributes, FileShare share, uint disposition,
    uint options, IntPtr eaBuffer, uint eaLength);

  [DllImport("kernel32.dll", ExactSpelling = true)]
  private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoNative info);

  [DllImport("kernel32.dll", ExactSpelling = true)]
  private static extern bool ReadFile(SafeFileHandle file, [Out] byte[] bytes, uint count, out uint read,
    IntPtr overlapped);
}
