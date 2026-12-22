using System.Diagnostics;
using System.Net;
using System.Net.Sockets;

namespace PocketPad.Core;

/// <summary>
/// Listens on UDP (default port 46821) for both packet types the phone sends —
/// 16-byte pad state and 12-byte trackpad — dispatching on the magic byte.
/// Drops stale/duplicate packets by sequence number (one shared seq space).
///
/// Packets carry no proof of who sent them, so a player slot only accepts the
/// address that passed the TCP handshake for it (<see cref="Bind"/>). An empty
/// slot accepts nothing.
/// </summary>
public sealed class UdpStateListener : IDisposable
{
    public const int DefaultPort = 46821;

    private readonly UdpClient _udp;
    private readonly ushort[] _lastSeq = new ushort[StatePacket.MaxPlayers];
    private readonly bool[] _first = { true, true, true, true };
    private readonly IPAddress?[] _owners = new IPAddress?[StatePacket.MaxPlayers];
    private readonly long[] _lastHeardMs = new long[StatePacket.MaxPlayers];

    // Guards the four arrays above, and is held while a packet is applied: Unbind
    // therefore waits for a packet already in progress, and none lands after it.
    private readonly object _gate = new();

    /// <summary>Fired for every accepted (fresh) pad state packet.</summary>
    public event Action<StatePacket, IPEndPoint>? StateReceived;

    /// <summary>Fired for every accepted (fresh) trackpad packet.</summary>
    public event Action<MousePacket, IPEndPoint>? MouseReceived;

    private volatile byte[]? _discoveryFingerprint;

    /// <summary>Fingerprint of the current pairing code; changes when the code is reset.</summary>
    public byte[]? DiscoveryFingerprint { set => _discoveryFingerprint = value; }

    /// <summary>The port actually bound (useful when constructed with port 0).</summary>
    public int Port => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;

    /// <param name="discoveryFingerprint">
    /// When set, answer discovery requests carrying this fingerprint
    /// (PROTOCOL.md "Discovery") so a paired phone can find this PC again.
    /// </param>
    /// <param name="address">Local address to listen on; all interfaces when null.</param>
    public UdpStateListener(int port = DefaultPort, byte[]? discoveryFingerprint = null, IPAddress? address = null)
    {
        _udp = address is null ? new UdpClient(port) : new UdpClient(new IPEndPoint(address, port));
        _discoveryFingerprint = discoveryFingerprint;
    }

    /// <summary>Receive loop; run until cancellation. Safe to call once.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udp.ReceiveAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (SocketException)
            {
                // Remote ICMP port-unreachable can surface here on Windows; keep listening.
                continue;
            }

            if (_discoveryFingerprint is { } fp && Discovery.IsRequestFor(result.Buffer, fp))
            {
                try
                {
                    await _udp.SendAsync(Discovery.Encode(Discovery.KindReply, fp), result.RemoteEndPoint, ct)
                        .ConfigureAwait(false);
                }
                catch (SocketException) { /* phone went away; it will retry */ }
                catch (OperationCanceledException) { break; }
                continue;
            }

            Handle(result.Buffer, result.RemoteEndPoint);
        }
    }

    /// <summary>
    /// Accept one pad/trackpad packet from any transport - UDP here, or a USB stream
    /// (<see cref="StreamStateListener"/>). Dispatches on the magic byte, drops packets
    /// from anyone but the slot's owner and stale packets per player. Never throws for a
    /// failing handler. Thread-safe: the two transports call it from different threads.
    /// </summary>
    public void Handle(byte[] buffer, IPEndPoint from)
    {
        ushort seq;
        byte player;
        bool isPad = StatePacket.TryDecode(buffer, out var pad);
        MousePacket mouse = default;
        if (isPad) { seq = pad.Seq; player = pad.Player; }
        else if (MousePacket.TryDecode(buffer, out mouse)) { seq = mouse.Seq; player = mouse.Player; }
        else return;

        lock (_gate)
        {
            if (_owners[player] is not { } owner || !SameHost(owner, from.Address))
                return; // empty slot, or not the phone that paired for it
            if (!_first[player] && !StatePacket.IsNewer(seq, _lastSeq[player]))
                return; // stale or duplicate for this player
            _first[player] = false;
            _lastSeq[player] = seq;
            _lastHeardMs[player] = Environment.TickCount64;

            try
            {
                if (isPad) StateReceived?.Invoke(pad, from);
                else MouseReceived?.Invoke(mouse, from);
            }
            catch (Exception e)
            {
                // One bad packet or driver call must not end the receive loop for every phone.
                Trace.TraceError($"PocketPad: input from player {player + 1} failed: {e}");
            }
        }
    }

    /// <summary>
    /// Give a player slot to the address that passed the handshake for it, and
    /// restart its sequence tracking.
    /// </summary>
    public void Bind(int player, IPAddress owner)
    {
        lock (_gate)
        {
            _owners[player] = Unmap(owner);
            _first[player] = true;
            _lastHeardMs[player] = Environment.TickCount64;
        }
    }

    /// <summary>
    /// Close a slot. When this returns, no handler is running for it and none will
    /// run until the next <see cref="Bind"/>.
    /// </summary>
    public void Unbind(int player)
    {
        lock (_gate) _owners[player] = null;
    }

    /// <summary>How long a bound slot has gone without a packet; zero for an empty slot.</summary>
    public TimeSpan Silence(int player)
    {
        lock (_gate)
        {
            return _owners[player] is null
                ? TimeSpan.Zero
                : TimeSpan.FromMilliseconds(Environment.TickCount64 - _lastHeardMs[player]);
        }
    }

    private static IPAddress Unmap(IPAddress a) => a.IsIPv4MappedToIPv6 ? a.MapToIPv4() : a;

    /// <summary>
    /// Same machine? A USB phone's control channel and packets both arrive from
    /// loopback (adb reverse), so any loopback address matches any other.
    /// </summary>
    private static bool SameHost(IPAddress owner, IPAddress from)
    {
        from = Unmap(from);
        return owner.Equals(from) || (IPAddress.IsLoopback(owner) && IPAddress.IsLoopback(from));
    }

    public void Dispose() => _udp.Dispose();
}
