using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using TieU.Desktop.Services;
using TieU.Storage;

namespace TieU.Desktop.Sync;

// Canonical numeric JSON only. No clipboard object, string, exception, identifier
// or path is ever supplied as a report field. Never search or enumerate Data.
internal sealed class WeekFile(AppFiles files)
{
  private const string Start = "{\"version\":1,\"desktop\":";
  private const string Middle = ",\"phone\":";
  private string Location => StoreFiles.LocalPath(Path.Combine(files.DataDirectory, "sync-week.json"));

  private static string Numbers(int[]? values) => values == null ? "null" :
    "[" + string.Join(",", values.Select(i => i.ToString(CultureInfo.InvariantCulture))) + "]";

  internal static bool Valid(int[] data, bool phone)
  {
    if (data.Length != WeekDiagnostics.Size || data[0] is < 1 or > 1000000000
        || data[1] is < 0 or > WeekDiagnostics.Minutes) return false;
    for (int i = 2; i < data.Length; i++)
    {
      int value = data[i];
      int day = (i - 2) / WeekDiagnostics.Fields;
      int field = (i - 2) % WeekDiagnostics.Fields;
      if (value is < 0 or > 1000000000 || (value > 0 && day * 1440 > data[1])) return false;
      if (field == 0 && value > 86400) return false;
      if (phone && field is 1 or 2 && value > data[i - field]) return false;
    }
    return true;
  }

  private static int[] Parse(string array, bool phone)
  {
    if (array.Length < 3 || array[0] != '[' || array[array.Length - 1] != ']')
      throw new InvalidDataException();
    var parts = array.Substring(1, array.Length - 2).Split(',');
    if (parts.Length != WeekDiagnostics.Size) throw new InvalidDataException();
    var data = new int[parts.Length];
    for (int i = 0; i < parts.Length; i++)
      if (!int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out data[i]))
        throw new InvalidDataException();
    if (!Valid(data, phone) || Numbers(data) != array) throw new InvalidDataException();
    return data;
  }

  internal (int[]? Desktop, int[]? Phone) Load()
  {
    string path = Location;
    if (!StoreFiles.Inspect(path, true)) return (null, null);
    using var file = StoreFiles.ReadFile(path);
    if (file.Length is < 1 or > 8192) throw new InvalidDataException();
    using var reader = new StreamReader(file, new UTF8Encoding(false, true), false);
    string data = reader.ReadToEnd();
    int middle = data.IndexOf(Middle, StringComparison.Ordinal);
    if (middle <= Start.Length || !data.StartsWith(Start, StringComparison.Ordinal)
        || !data.EndsWith("}", StringComparison.Ordinal)) throw new InvalidDataException();
    int offset = middle + Middle.Length;
    var local = Parse(data.Substring(Start.Length, middle - Start.Length), false);
    string remote = data.Substring(offset, data.Length - offset - 1);
    return (local, remote == "null" ? null : Parse(remote, true));
  }

  internal void Save(int[] local, int[]? phone)
  {
    if (!Valid(local, false) || (phone != null && !Valid(phone, true))) throw new InvalidDataException();
    string path = Location;
    string temporary = path + ".pending";
    byte[] bytes = Encoding.ASCII.GetBytes(Start + Numbers(local) + Middle + Numbers(phone) + "}");
    Remove(temporary);
    try
    {
      using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
      {
        file.Write(bytes, 0, bytes.Length);
        file.Flush(true);
      }
      if (StoreFiles.Inspect(path, true)) File.Replace(temporary, path, null);
      else File.Move(temporary, path);
    }
    finally { Remove(temporary); }
  }

  private static void Remove(string path)
  {
    if (StoreFiles.Inspect(path, true)) File.Delete(path);
  }

  internal void Clear()
  {
    string path = Location;
    Remove(path);
    Remove(path + ".pending");
  }
}
