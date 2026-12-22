using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Nefarius.ViGEm.Client;
using Nefarius.ViGEm.Client.Exceptions;
using Nefarius.ViGEm.Client.Targets;
using Nefarius.ViGEm.Client.Targets.Xbox360;

namespace PocketPad.Core;

/// <summary>
/// The whole PC side in one object: virtual Xbox pad, control server, UDP
/// listener, mouse injection. UIs (WPF app, dev CLI) subscribe to events and
/// render — they never touch sockets or ViGEm directly.
///
/// Throws <see cref="DriverMissingException"/> from the constructor when the
/// ViGEm bus driver is not installed.
/// </summary>
public sealed class LinkSession : IDisposable
{
    public sealed class DriverMissingException(Exception inner)
        : Exception("The ViGEm bus driver is not installed.", inner);

    private ViGEmClient _vigem;
    private readonly IXbox360Controller?[] _pads = new IXbox360Controller?[StatePacket.MaxPlayers];
    // _joined, _retryAtMs and _disposed are guarded by _padLock, like _pads.
    private readonly bool[] _joined = new bool[StatePacket.MaxPlayers];
    private readonly long[] _retryAtMs = new long[StatePacket.MaxPlayers];
    private bool _disposed;
    private readonly object _padLock = new();
    private readonly ControlServer _control;
    private readonly UdpStateListener _udp;
    private readonly StreamStateListener _stream;
    private readonly UsbBridge _usb = new();
    private readonly MouseInjector _mouse = new();
    private readonly CancellationTokenSource _cts = new();
    private long _packets;
    private int _phoneCount;

    /// <summary>
    /// Pairing token. Random per session unless the caller passes a persisted
    /// one (the ship app does — see <see cref="PairingCode"/>).
    /// </summary>
    public string Token { get; private set; }

    /// <summary>Phone connected: (player, device name, remote address).</summary>
    public event Action<int, string, IPEndPoint>? PhoneConnected;

    /// <summary>A phone left: (player, phones still connected).</summary>
    public event Action<int, int>? PhoneDisconnected;

    /// <summary>Phone-measured round-trip: (player, ms).</summary>
    public event Action<int, int>? LatencyReported;

    /// <summary>A phone plugged in by USB was set up and can now connect: (adb serial, model).</summary>
    public event Action<string, string>? UsbPhoneReady
    {
        add => _usb.PhoneReady += value;
        remove => _usb.PhoneReady -= value;
    }

    public long PacketsReceived => Interlocked.Read(ref _packets);

    public int PhoneCount => Volatile.Read(ref _phoneCount);

    public LinkSession(string? token = null)
    {
        try
        {
            _vigem = new ViGEmClient();
        }
        catch (Exception e)
        {
            throw new DriverMissingException(e);
        }

        Token = token ?? PairingCode.Generate();

        // Both listeners bind in their constructors, so either can throw
        // SocketException on a port clash. A faulting constructor hands the
        // caller no reference, so nothing downstream can ever release the
        // driver handle or the connected pad — unwind them here instead of
        // leaving a phantom controller attached until the process exits.
        IXbox360Controller? pad0 = null;
        ControlServer? control = null;
        UdpStateListener? udp = null;
        StreamStateListener? stream = null;
        try
        {
            // Player 0's pad stays alive for the whole session so a game launched
            // before the phone connects still finds a controller. Pads 1-3 are
            // created when their phone joins and released when it leaves.
            pad0 = CreatePad();

            control = new ControlServer(Token);
            udp = new UdpStateListener(discoveryFingerprint: Discovery.Fingerprint(Token));
            stream = new StreamStateListener(udp);
        }
        catch
        {
            stream?.Dispose();
            udp?.Dispose();
            control?.Dispose();
            try { pad0?.Disconnect(); } catch (InvalidOperationException) { /* never connected */ }
            _vigem.Dispose();
            throw;
        }

        _pads[0] = pad0;
        _control = control;
        _udp = udp;
        _stream = stream;

        _control.StateSilence = _udp.Silence;
        _control.ClientConnected += (player, name, ep) =>
        {
            lock (_padLock)
            {
                if (_disposed) return;
                _pads[player] ??= CreatePad(); // throws: this phone never joined
                _joined[player] = true;
            }
            _udp.Bind(player, ep.Address);
            Interlocked.Increment(ref _phoneCount);
            PhoneConnected?.Invoke(player, name, ep);
        };
        _control.ClientDisconnected += player =>
        {
            // First: packets still in flight must not undo the release below.
            _udp.Unbind(player);
            lock (_padLock)
            {
                // A phone whose pad could not be created is also reported here;
                // it was never counted and owns nothing.
                if (!_joined[player]) return;
                _joined[player] = false;
                ReleasePad(player);
            }
            _mouse.Release(player);
            var remaining = Interlocked.Decrement(ref _phoneCount);
            PhoneDisconnected?.Invoke(player, remaining);
        };
        _control.LatencyReported += (player, ms) => LatencyReported?.Invoke(player, ms);

        _udp.StateReceived += (state, _) =>
        {
            lock (_padLock)
            {
                if (_joined[state.Player]) Submit(state);
            }
            Interlocked.Increment(ref _packets);
        };
        _udp.MouseReceived += (m, _) => { _mouse.Apply(m); Interlocked.Increment(ref _packets); };
    }

    /// <summary>Start both servers. Returns the running task (faults on fatal errors).</summary>
    public Task RunAsync() =>
        StopAllOnFirstFault(_cts, _control.RunAsync(_cts.Token), _udp.RunAsync(_cts.Token),
            _stream.RunAsync(_cts.Token), _usb.RunAsync(_cts.Token));

    /// <summary>
    /// Task.WhenAll waits for every loop, and the healthy ones run until quit, so
    /// one dead server would never be reported. This stops the rest and faults as
    /// soon as any loop does. A loop that merely ends (no adb) is not a fault.
    /// </summary>
    internal static async Task StopAllOnFirstFault(CancellationTokenSource stop, params Task[] loops)
    {
        var running = loops.ToList();
        while (running.Count > 0)
        {
            var done = await Task.WhenAny(running).ConfigureAwait(false);
            running.Remove(done);
            if (done.IsFaulted)
            {
                stop.Cancel();
                await done.ConfigureAwait(false); // rethrows
            }
        }
    }

    /// <summary>
    /// Switch to a new pairing code and drop every connected phone, so nothing
    /// paired with the old one stays on. The caller persists it.
    /// </summary>
    public void ResetToken(string token)
    {
        Token = token;
        _control.Token = token;
        _udp.DiscoveryFingerprint = Discovery.Fingerprint(token);
        _control.DisconnectAll();
    }

    /// <summary>Kick every connected phone off (the UI's Disconnect button).</summary>
    public void DisconnectPhones() => _control.DisconnectAll();

    /// <summary>
    /// The machine's primary LAN IPv4 — the address a phone on the same network
    /// should dial. Falls back to the first non-loopback IPv4.
    /// </summary>
    public static IPAddress PrimaryIPv4()
    {
        try
        {
            // Routing trick: no packet is sent, but the OS picks the outbound
            // interface, whose address is the one to show the user.
            using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            probe.Connect("8.8.8.8", 65530);
            if (probe.LocalEndPoint is IPEndPoint ep && !IPAddress.IsLoopback(ep.Address))
                return ep.Address;
        }
        catch (SocketException) { /* offline — fall through */ }

        // Offline (e.g. a phone hotspot with no internet): prefer a real LAN
        // address over a 169.254.x.x self-assigned one, which no phone can reach.
        IPAddress[] all;
        try { all = Dns.GetHostEntry(Dns.GetHostName()).AddressList; }
        catch (SocketException) { return IPAddress.Loopback; }
        var candidates = all
            .Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(ip))
            .ToList();
        return candidates.FirstOrDefault(ip => !IsLinkLocal(ip))
            ?? candidates.FirstOrDefault()
            ?? IPAddress.Loopback;
    }

    private static bool IsLinkLocal(IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return b[0] == 169 && b[1] == 254;
    }

    /// <summary>QR payload the phone app understands (PROTOCOL.md pairing).</summary>
    public string PairingUri(IPAddress host) =>
        $"pocketpad://pair?host={host}&tcp={ControlServer.DefaultPort}&token={Token}";

    /// <summary>A plugged-in virtual pad that sends only when told to.</summary>
    private IXbox360Controller CreatePad()
    {
        var pad = _vigem.CreateXbox360Controller();
        // On by default, which makes every Set* call its own driver report: a game
        // could poll between them and read a state the player never made.
        pad.AutoSubmitReport = false;
        pad.Connect();
        return pad;
    }

    /// <summary>Apply one packet; a pad the driver no longer accepts is recreated. Holds _padLock.</summary>
    private void Submit(StatePacket s)
    {
        int player = s.Player;
        try
        {
            if (_pads[player] is null)
            {
                if (Environment.TickCount64 < _retryAtMs[player]) return;
                _pads[player] = CreatePad();
            }
            ApplyState(_pads[player]!, s);
        }
        catch (Exception e)
        {
            Trace.TraceError($"PocketPad: virtual pad {player + 1} failed, recreating it: {e}");
            _retryAtMs[player] = Environment.TickCount64 + 1000;
            if (e is VigemBusInvalidHandleException) ReopenDriver();
            else DropPad(player);
        }
    }

    /// <summary>The bus handle died: every pad went with it. Holds _padLock.</summary>
    private void ReopenDriver()
    {
        ViGEmClient fresh;
        try { fresh = new ViGEmClient(); }
        catch (Exception e)
        {
            Trace.TraceError($"PocketPad: the ViGEm driver cannot be reopened: {e.Message}");
            return; // the next packet tries again
        }
        for (int i = 0; i < _pads.Length; i++) DropPad(i); // each comes back with its next packet
        _vigem.Dispose();
        _vigem = fresh;
    }

    /// <summary>Let go of everything a leaving phone held. Holds _padLock.</summary>
    private void ReleasePad(int player)
    {
        if (_pads[player] is not { } pad) return;
        if (player != 0) // player 0's pad survives for relaunch-free reconnects
        {
            DropPad(player); // unplugging releases everything
            return;
        }
        try { ApplyState(pad, new StatePacket(0, PadButtons.None, Dpad.Neutral, 0, 0, 0, 0)); }
        catch (Exception e)
        {
            Trace.TraceError($"PocketPad: virtual pad 1 failed: {e}");
            DropPad(player);
        }
    }

    private void DropPad(int player)
    {
        var pad = _pads[player];
        _pads[player] = null;
        try { pad?.Disconnect(); }
        catch (Exception e) { Trace.TraceError($"PocketPad: could not unplug pad {player + 1}: {e.Message}"); }
    }

    private static void ApplyState(IXbox360Controller pad, StatePacket s)
    {
        var b = s.Buttons;
        pad.SetButtonState(Xbox360Button.A, b.HasFlag(PadButtons.A));
        pad.SetButtonState(Xbox360Button.B, b.HasFlag(PadButtons.B));
        pad.SetButtonState(Xbox360Button.X, b.HasFlag(PadButtons.X));
        pad.SetButtonState(Xbox360Button.Y, b.HasFlag(PadButtons.Y));
        pad.SetButtonState(Xbox360Button.LeftShoulder, b.HasFlag(PadButtons.LB));
        pad.SetButtonState(Xbox360Button.RightShoulder, b.HasFlag(PadButtons.RB));
        pad.SetButtonState(Xbox360Button.Back, b.HasFlag(PadButtons.Back));
        pad.SetButtonState(Xbox360Button.Start, b.HasFlag(PadButtons.Start));
        pad.SetButtonState(Xbox360Button.LeftThumb, b.HasFlag(PadButtons.L3));
        pad.SetButtonState(Xbox360Button.RightThumb, b.HasFlag(PadButtons.R3));

        pad.SetSliderValue(Xbox360Slider.LeftTrigger, b.HasFlag(PadButtons.LT) ? (byte)255 : (byte)0);
        pad.SetSliderValue(Xbox360Slider.RightTrigger, b.HasFlag(PadButtons.RT) ? (byte)255 : (byte)0);

        (bool up, bool right, bool down, bool left) = s.Dpad switch
        {
            Dpad.Up        => (true, false, false, false),
            Dpad.UpRight   => (true, true, false, false),
            Dpad.Right     => (false, true, false, false),
            Dpad.DownRight => (false, true, true, false),
            Dpad.Down      => (false, false, true, false),
            Dpad.DownLeft  => (false, false, true, true),
            Dpad.Left      => (false, false, false, true),
            Dpad.UpLeft    => (true, false, false, true),
            _              => (false, false, false, false),
        };
        pad.SetButtonState(Xbox360Button.Up, up);
        pad.SetButtonState(Xbox360Button.Right, right);
        pad.SetButtonState(Xbox360Button.Down, down);
        pad.SetButtonState(Xbox360Button.Left, left);

        pad.SetAxisValue(Xbox360Axis.LeftThumbX, s.Lx);
        pad.SetAxisValue(Xbox360Axis.LeftThumbY, s.Ly);
        pad.SetAxisValue(Xbox360Axis.RightThumbX, s.Rx);
        pad.SetAxisValue(Xbox360Axis.RightThumbY, s.Ry);

        pad.SubmitReport();
    }

    public void Dispose()
    {
        _cts.Cancel();
        lock (_padLock)
        {
            _disposed = true;
            for (int i = 0; i < _pads.Length; i++)
            {
                _joined[i] = false;
                DropPad(i);
            }
        }
        _mouse.ReleaseAll();
        _control.Dispose();
        _stream.Dispose();
        _udp.Dispose();
        _vigem.Dispose();
        _cts.Dispose();
    }
}
