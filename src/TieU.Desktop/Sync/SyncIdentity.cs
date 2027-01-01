using System;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using TieU.Desktop.Services;
using TieU.Storage;

namespace TieU.Desktop.Sync;

/// <summary>The only persistent network credentials live outside the history database.</summary>
internal sealed class SyncIdentity
{
  private static readonly byte[] Purpose = Encoding.ASCII.GetBytes("TieU.LanPair.v1");
  public const int Port = 39768;
  public readonly IPAddress Address;
  public readonly Guid Binding;
  private readonly byte[] _pfx;
  private readonly byte[] _token;
  public readonly bool Enabled;
  public readonly bool Replace;

  private SyncIdentity(IPAddress address, Guid binding, byte[] pfx, byte[] token, bool enabled, bool replace)
  {
    Address = address;
    Binding = binding;
    _pfx = pfx;
    _token = token;
    Enabled = enabled;
    Replace = replace;
  }

  public static bool IsLan(IPAddress address)
  {
    var ip = address.GetAddressBytes();
    return ip.Length == 4 && (ip[0] == 10 || (ip[0] == 192 && ip[1] == 168)
      || (ip[0] == 172 && ip[1] >= 16 && ip[1] <= 31));
  }

  public static SyncIdentity Create(IPAddress address)
  {
    if (!IsLan(address)) throw new ArgumentException();
    using var rsa = new RSACng(2048);
    var request = new CertificateRequest("CN=TieU LAN", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
    request.CertificateExtensions.Add(new X509KeyUsageExtension(
      X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
    request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
      new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false));
    var now = DateTimeOffset.UtcNow;
    using var cert = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(2));
    var token = new byte[32];
    using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(token);
    return new SyncIdentity(address, Guid.NewGuid(), cert.Export(X509ContentType.Pfx), token, true, false);
  }

  // Schannel on .NET Framework requires a user key container. Do not use
  // PersistKeySet or add the certificate to the Windows trust store.
  public X509Certificate2 Certificate() => new(_pfx, (string?)null, X509KeyStorageFlags.UserKeySet);

  public string Invitation(X509Certificate2 certificate)
  {
    using var sha = SHA256.Create();
    static string Encode(byte[] data) =>
      Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    return $"tieu://pair/1/{Address}/{Port}/{Encode(sha.ComputeHash(certificate.RawData))}/{Encode(_token)}";
  }

  public bool Matches(byte[]? token)
  {
    if (token == null || token.Length != _token.Length) return false;
    int difference = 0;
    for (int i = 0; i < token.Length; i++) difference |= token[i] ^ _token[i];
    return difference == 0;
  }

  public SyncIdentity Bind(byte[] key) => new(Address, Binding, _pfx, key, true, false);
  public SyncIdentity Options(bool enabled, bool replace) => new(Address, Binding, _pfx, _token, enabled, replace);

  private static string Location(AppFiles files) =>
    StoreFiles.LocalPath(Path.Combine(files.DataDirectory, "phone.pair"));

  public void Save(AppFiles files)
  {
    string path = Location(files);
    using var data = new MemoryStream();
    using var writer = new BinaryWriter(data);
    writer.Write(Address.GetAddressBytes());
    writer.Write(Binding.ToByteArray());
    writer.Write(_token);
    writer.Write(Enabled);
    writer.Write(Replace);
    writer.Write(_pfx);
    var sealedData = ProtectedData.Protect(data.ToArray(), Purpose, DataProtectionScope.CurrentUser);
    string temp = path + "." + Guid.NewGuid().ToString("N");
    using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
    {
      stream.Write(sealedData, 0, sealedData.Length);
      stream.Flush(true);
    }
    try
    {
      if (StoreFiles.Inspect(path, true)) File.Replace(temp, path, null);
      else File.Move(temp, path);
    }
    finally { if (File.Exists(temp)) File.Delete(temp); }
  }

  public static SyncIdentity? Load(AppFiles files)
  {
    string path = Location(files);
    if (!StoreFiles.Inspect(path, true)) return null;
    using var handle = StoreFiles.ReadFile(path);
    if (handle.Length is < 64 or > 16384) throw new InvalidDataException();
    using var raw = new BinaryReader(handle);
    byte[] data = ProtectedData.Unprotect(SyncProtocol.Read(raw, (int)handle.Length), Purpose,
      DataProtectionScope.CurrentUser);
    using var reader = new BinaryReader(new MemoryStream(data, false));
    var address = new IPAddress(SyncProtocol.Read(reader, 4));
    if (!IsLan(address)) throw new InvalidDataException();
    var id = new Guid(SyncProtocol.Read(reader, 16));
    var token = SyncProtocol.Read(reader, 32);
    bool enabled = reader.ReadBoolean(), replace = reader.ReadBoolean();
    return new SyncIdentity(address, id, reader.ReadBytes(16384), token, enabled, replace);
  }

  public static void Delete(AppFiles files)
  {
    string path = Location(files);
    if (StoreFiles.Inspect(path, true)) File.Delete(path);
  }
}
