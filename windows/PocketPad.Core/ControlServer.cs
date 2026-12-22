using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PocketPad.Core;

/// <summary>
/// TCP control channel (default port 46822). JSON lines per PROTOCOL.md v1:
/// hello/welcome/reject handshake, ping/pong for the latency meter, bye.
/// Up to <see cref="StatePacket.MaxPlayers"/> phones at once, each assigned the
/// lowest free player slot in its welcome; a fifth is rejected with "busy".
/// </summary>
public sealed class ControlServer : IDisposable
{
    public const int DefaultPort = 46822;
    private const int ProtocolVersion = 1;

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>Longest control line accepted; real messages are well under 200 bytes.</summary>
    private const int MaxLineBytes = 4096;

    // Connections that have not finished their hello. Loopback (USB) is not counted,
    // so nothing on the network can crowd out a plugged-in phone.
    private const int MaxPending = 16;
    private const int MaxPendingPerHost = 4;

    private readonly Dictionary<IPAddress, int> _pending = new();
    private readonly TcpListener _listener;
    private volatile string _token;
    private readonly TcpClient?[] _slots = new TcpClient?[StatePacket.MaxPlayers];
    private readonly object _slotLock = new();

    /// <summary>Phone completed the handshake: (player, device name, remote).</summary>
    public event Action<int, string, IPEndPoint>? ClientConnected;

    /// <summary>A phone left (bye, EOF, or error): (player).</summary>
    public event Action<int>? ClientDisconnected;

    /// <summary>A phone reported its measured round-trip: (player, ms).</summary>
    public event Action<int, int>? LatencyReported;

    /// <summary>The pairing code a Wi-Fi phone must present; applies to new connections.</summary>
    public string Token { set => _token = value; }

    /// <summary>How long a new connection has to send a complete hello.</summary>
    public TimeSpan HandshakeTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a player's state packets have been missing. When set, a phone
    /// silent for <see cref="StateTimeout"/> is dropped (PROTOCOL.md: a phone
    /// that walks out of range or dies never closes its TCP connection).
    /// </summary>
    public Func<int, TimeSpan>? StateSilence { get; set; }

    public TimeSpan StateTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The port actually bound (useful when constructed with port 0).</summary>
    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <param name="address">Local address to listen on; all interfaces when null.</param>
    public ControlServer(string token, int port = DefaultPort, IPAddress? address = null)
    {
        _token = token;
        _listener = new TcpListener(address ?? IPAddress.Any, port);
        // Bind here, not in RunAsync, so a port clash throws SocketException
        // from the constructor exactly as UdpStateListener's does. While the
        // bind was deferred, a taken TCP port left a fully constructed session
        // showing a pairing QR that could never be answered, with the failure
        // arriving later as a generic "network problem" box.
        _listener.Start();
    }

    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await AcceptLoop.NextAsync(_listener, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                _ = HandleClientAsync(client, ct); // fire-and-forget per connection
            }
        }
        finally
        {
            _listener.Stop();
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using var owned = client; // not "_": that name is needed for a discard below
        client.NoDelay = true;
        var remote = (IPEndPoint)client.Client.RemoteEndPoint!;
        var stream = client.GetStream();
        var reader = new LineReader(stream, MaxLineBytes);
        if (!TryAdmit(remote.Address))
            return;
        bool pending = true;

        int player = -1;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        try
        {
            // ---- handshake ----
            Msg? hello;
            using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                deadline.CancelAfter(HandshakeTimeout);
                hello = await ReadMsgAsync(reader, deadline.Token).ConfigureAwait(false);
            }
            Release(remote.Address);
            pending = false;
            if (hello is null || hello.T != "hello")
                return;

            if (hello.V != ProtocolVersion)
            {
                await SendAsync(stream, new Msg { T = "reject", Reason = "version" }, ct).ConfigureAwait(false);
                return;
            }
            // A phone on the USB cable arrives through adb reverse, i.e. from this PC's own
            // loopback: being plugged in is the pairing, so it needs no code.
            if (PairingCode.Normalize(hello.Token) != PairingCode.Normalize(_token)
                && !IPAddress.IsLoopback(remote.Address))
            {
                await SendAsync(stream, new Msg { T = "reject", Reason = "token" }, ct).ConfigureAwait(false);
                return;
            }
            lock (_slotLock)
            {
                for (int i = 0; i < _slots.Length; i++)
                    if (_slots[i] is null) { player = i; _slots[i] = client; break; }
            }
            if (player < 0)
            {
                await SendAsync(stream, new Msg { T = "reject", Reason = "busy" }, ct).ConfigureAwait(false);
                return;
            }

            await SendAsync(stream,
                new Msg { T = "welcome", V = ProtocolVersion, Udp = UdpStateListener.DefaultPort, Stream = StreamStateListener.DefaultPort, Player = player }, ct)
                .ConfigureAwait(false);
            ClientConnected?.Invoke(player, hello.Name ?? "phone", remote);
            if (StateSilence is { } silence)
                _ = DropWhenSilentAsync(client, player, silence, session.Token);

            // ---- session loop: answer pings until bye/EOF ----
            while (!ct.IsCancellationRequested)
            {
                var msg = await ReadMsgAsync(reader, ct).ConfigureAwait(false);
                if (msg is null || msg.T == "bye")
                    break;
                if (msg.T == "ping")
                    await SendAsync(stream, new Msg { T = "pong", Id = msg.Id, Ts = msg.Ts }, ct).ConfigureAwait(false);
                else if (msg.T == "lat" && msg.Ms is int ms)
                    LatencyReported?.Invoke(player, ms);
            }
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // connection dropped; fall through to cleanup
        }
        finally
        {
            session.Cancel();
            if (pending)
                Release(remote.Address);
            if (player >= 0)
            {
                // Clean up first, free the slot afterwards: a new phone must not
                // take the slot while the old one's cleanup is still to run.
                try { ClientDisconnected?.Invoke(player); }
                finally { lock (_slotLock) { _slots[player] = null; } }
            }
        }
    }

    /// <summary>Close a connection whose phone stopped sending; the session loop then cleans up.</summary>
    private async Task DropWhenSilentAsync(TcpClient client, int player,
        Func<int, TimeSpan> silence, CancellationToken ct)
    {
        try
        {
            while (silence(player) < StateTimeout)
                await Task.Delay(StateTimeout / 10, ct).ConfigureAwait(false);
            client.Close();
        }
        catch (OperationCanceledException) { /* the session ended by itself */ }
    }

    /// <summary>Count a connection that has yet to say hello; false when there are too many.</summary>
    internal bool TryAdmit(IPAddress host)
    {
        if (IPAddress.IsLoopback(host)) return true;
        lock (_pending)
        {
            _pending.TryGetValue(host, out int mine);
            if (mine >= MaxPendingPerHost || _pending.Values.Sum() >= MaxPending) return false;
            _pending[host] = mine + 1;
            return true;
        }
    }

    /// <summary>A connection counted by <see cref="TryAdmit"/> finished or failed its hello.</summary>
    internal void Release(IPAddress host)
    {
        if (IPAddress.IsLoopback(host)) return;
        lock (_pending)
        {
            if (!_pending.TryGetValue(host, out int mine)) return;
            if (mine <= 1) _pending.Remove(host);
            else _pending[host] = mine - 1;
        }
    }

    /// <summary>Force-drop every connected phone (the UI's Disconnect button).</summary>
    public void DisconnectAll()
    {
        lock (_slotLock)
        {
            foreach (var c in _slots)
            {
                try { c?.Close(); }
                catch (ObjectDisposedException) { /* already gone */ }
            }
        }
    }

    private static async Task<Msg?> ReadMsgAsync(LineReader reader, CancellationToken ct)
    {
        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
        if (line is null) return null;
        try
        {
            return JsonSerializer.Deserialize<Msg>(line, JsonOpts);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task SendAsync(NetworkStream stream, Msg msg, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(msg, JsonOpts) + "\n");
        await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
    }

    public void Dispose() => _listener.Dispose();

    /// <summary>Wire shape of every control message (PROTOCOL.md v1).</summary>
    public sealed class Msg
    {
        [JsonPropertyName("t")] public string? T { get; set; }
        [JsonPropertyName("v")] public int? V { get; set; }
        [JsonPropertyName("name")] public string? Name { get; set; }
        [JsonPropertyName("token")] public string? Token { get; set; }
        [JsonPropertyName("udp")] public int? Udp { get; set; }
        [JsonPropertyName("stream")] public int? Stream { get; set; }
        [JsonPropertyName("reason")] public string? Reason { get; set; }
        [JsonPropertyName("id")] public long? Id { get; set; }
        [JsonPropertyName("ts")] public long? Ts { get; set; }
        [JsonPropertyName("ms")] public int? Ms { get; set; }
        [JsonPropertyName("player")] public int? Player { get; set; }
    }
}
