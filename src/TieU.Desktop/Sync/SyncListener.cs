using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using TieU.Capture;
using TieU.Storage;

namespace TieU.Desktop.Sync;

/// <summary>Bound to one interface and one device. At most two handshakes may be in progress.</summary>
internal sealed class SyncListener : IDisposable
{
  private readonly TcpListener _listener;
  private readonly X509Certificate2 _certificate;
  private readonly HashSet<TcpClient> _clients = new();
  private readonly LanSync _owner;
  private readonly object _gate = new();
  private bool _closed;
  private int _serving;
  private LiveCopies.Checkpoint? _checkpoint;
  private long _readySince;
  private long _afterWake;
  internal bool ExchangedWithPhone => Interlocked.Read(ref _readySince) > 0;
  private long _labOfflineUntil;
  private Timer? _expiry;
  private readonly bool _loopback;

  public SyncListener(LanSync owner, SyncIdentity identity, bool invite, bool loopback, long afterWake = 0)
  {
    _afterWake = afterWake;
    _owner = owner;
    _loopback = loopback;
    _listener = new TcpListener(loopback ? IPAddress.Loopback : identity.Address, SyncIdentity.Port);
    _listener.ExclusiveAddressUse = true;
    _certificate = identity.Certificate();
    try
    {
      _listener.Start(4);
      if (invite) Code = identity.Invitation(_certificate);
    }
    catch { _certificate.Dispose(); _listener.Stop(); throw; }
  }

  public string? Code { get; private set; }
  internal void DropLinkForTest(TimeSpan duration)
  {
    if (!_loopback || duration <= TimeSpan.Zero || duration > TimeSpan.FromMinutes(1))
      throw new InvalidOperationException();
    lock (_gate)
    {
      _labOfflineUntil = LanSync.Now + (long)duration.TotalMilliseconds;
      foreach (var client in _clients) client.Close();
    }
  }

  public void Paired()
  {
    Code = null;
    Interlocked.Exchange(ref _expiry, null)?.Dispose();
  }

  public void Start()
  {
    if (Code != null) _expiry = new Timer(_ => _owner.Expire(this), null, 120000, Timeout.Infinite);
    _ = AcceptAsync();
  }

  private async Task AcceptAsync()
  {
    try
    {
      while (true)
      {
        var client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
        lock (_gate)
        {
          var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
          if (_closed || _clients.Count >= 2 || remote == null || (_loopback && LanSync.Now < _labOfflineUntil) ||
              !(_loopback ? IPAddress.IsLoopback(remote) : SyncIdentity.IsLan(remote)))
          {
            client.Close();
            if (_closed) return;
            continue;
          }
          _clients.Add(client);
        }
        _ = Task.Run(() => Handle(client));
      }
    }
    catch (Exception e) { _owner.Failed(this, e); }
  }

  private void Handle(TcpClient client)
  {
    bool serving = false;
    LiveCopies? copies = null;
    bool reconnectNegotiated = false, exchanged = false;
    try
    {
      client.NoDelay = true;
      client.ReceiveTimeout = client.SendTimeout = 12000;
      using var timer = new Timer(_ => client.Close(), null, 13000, Timeout.Infinite);
      using var stream = new SslStream(client.GetStream());
      stream.AuthenticateAsServer(_certificate, false, SslProtocols.Tls12, false);
      using var input = new BinaryReader(stream, Encoding.UTF8, true);
      var hello = SyncProtocol.Hello(input);
      if (Interlocked.CompareExchange(ref _serving, 1, 0) != 0) return;
      serving = true;
      if (!_owner.Authorize(this, hello.Invite, hello.Key)) { stream.WriteByte(0); return; }
      var greeting = new byte[9];
      greeting[0] = 1;
      uint initialSequence = ClipboardWriter.CurrentSequence;
      long connectedAt = LanSync.Now;
      copies = new LiveCopies(connectedAt, initialSequence, _checkpoint);
      // A probe, enrollment or aborted first request is not a working
      // session. Only a previous completed exchange can arm this connection.
      if (!copies.CanResume) _readySince = 0;
      long resumeAfter = _readySince > 0 ? _readySince : _afterWake;
      BitConverter.GetBytes(IPAddress.HostToNetworkOrder(connectedAt)).CopyTo(greeting, 1);
      stream.Write(greeting, 0, greeting.Length);
      client.ReceiveTimeout = 24000;
      bool first = true, codesNegotiated = false, canProbe = false, reconnectSeen = false;
      bool weekProtocol = false, requestedWeek = false, startupProbed = false;
      while (true)
      {
        timer.Change(30000, Timeout.Infinite);
        var request = SyncProtocol.Receive(input, codesNegotiated, reconnectNegotiated && !reconnectSeen,
          copies.Startup?.Accepting == true);
        if (!copies.ClockStable()) return;
        if (request.After == SyncProtocol.CodeProbe)
        {
          if (!first) throw new InvalidDataException();
          // Neither probe is an acknowledgement or a history query.
          SyncProtocol.Send(stream, SyncProtocol.CodeProbe, Array.Empty<SyncText>(), connectedAt);
          codesNegotiated = true;
          canProbe = true;
          first = false;
          continue;
        }
        if (request.After == SyncProtocol.ReconnectProbe)
        {
          if (!canProbe) throw new InvalidDataException();
          canProbe = false;
          SyncProtocol.Send(stream, SyncProtocol.CodeProbe, Array.Empty<SyncText>(), connectedAt);
          reconnectNegotiated = true;
          continue;
        }
        canProbe = false;
        if (request.After == SyncProtocol.WeekProbe)
        {
          if (!reconnectNegotiated || exchanged || weekProtocol) throw new InvalidDataException();
          SyncProtocol.Send(stream, SyncProtocol.CodeProbe, Array.Empty<SyncText>(), connectedAt);
          weekProtocol = true;
          continue;
        }
        // No extension bytes until both apps have negotiated the fixed format.
        // A disabled desktop consumes but never stores a crossed in-flight report.
        var report = weekProtocol ? SyncProtocol.ReceiveWeek(input) : null;
        if (request.After == SyncProtocol.StartupProbe)
        {
          if (!weekProtocol || exchanged || startupProbed || report != null) throw new InvalidDataException();
          startupProbed = true;
          copies.Startup = _owner.TakeStartup(this, connectedAt);
          SyncProtocol.Send(stream, copies.Startup == null ? 0 : SyncProtocol.CodeProbe,
            Array.Empty<SyncText>(), connectedAt, false);
          continue;
        }
        if (!exchanged && !startupProbed) _owner.CancelStartup(this);
        foreach (var item in request.Items) reconnectSeen |= item.Reconnect;
        exchanged = true;
        var result = _owner.Exchange(this, request.After, request.Items, copies, first);
        if (!copies.ClockStable()) return;
        first = false;
        if (requestedWeek && report != null) _owner.PhoneReport(this, report);
        requestedWeek = weekProtocol && _owner.Week.WantsPhone;
        long resume = weekProtocol && resumeAfter > 0 && !copies.RefreshClock && result.Items.Count != 0
          ? _owner.ResumeSequence(this, resumeAfter, connectedAt, result.Tail, result.Items) : 0;
        SyncProtocol.Send(stream, result.Cursor, result.Items, connectedAt, weekProtocol ? requestedWeek : null, resume);
        _afterWake = 0;
        if (resume != 0) resumeAfter = 0;
        if (!weekProtocol) _readySince = 0;
        else if (_readySince == 0) _readySince = LanSync.Now;
        if (copies.RefreshClock) return;
      }
    }
    catch (Exception e) when (e is IOException or AuthenticationException or SocketException
       or ObjectDisposedException or OperationCanceledException or DecoderFallbackException)
    {
      // A sleeping peer will reconnect. Never log untrusted payloads or endpoints.
    }
    catch (Exception e) { _owner.TransferFailed(this, e); }
    finally
    {
      if (serving)
      {
        // A broken handshake before capability negotiation must not erase
        // the checkpoint from the last working connection.
        if (copies != null && (reconnectNegotiated || exchanged))
          _checkpoint = reconnectNegotiated ? copies.Disconnect() : null;
        _owner.Offline(this);
        Interlocked.Exchange(ref _serving, 0);
      }
      client.Close();
      lock (_gate)
      {
        _clients.Remove(client);
        if (_closed && _clients.Count == 0) _certificate.Dispose();
      }
    }
  }

  public void Dispose()
  {
    lock (_gate)
    {
      if (_closed) return;
      _closed = true;
      Paired();
      _listener.Stop();
      foreach (var client in _clients) client.Close();
      if (_clients.Count == 0) _certificate.Dispose();
    }
  }
}
