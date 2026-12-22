using System.Net;
using PocketPad.Core;
using Xunit;

namespace PocketPad.Core.Tests;

/// <summary>Who may feed which player slot. Packets go straight to Handle; nothing is sent.</summary>
public class UdpStateListenerTests
{
    private static readonly IPAddress Phone = IPAddress.Parse("192.168.1.50");
    private static readonly IPAddress Stranger = IPAddress.Parse("192.168.1.66");

    private static UdpStateListener Listener(List<int> seen)
    {
        var udp = new UdpStateListener(port: 0, address: IPAddress.Loopback);
        udp.StateReceived += (s, _) => seen.Add(s.Player);
        udp.MouseReceived += (m, _) => seen.Add(m.Player);
        return udp;
    }

    private static byte[] Pad(ushort seq, byte player = 0)
    {
        var b = new byte[StatePacket.Size];
        new StatePacket(seq, PadButtons.A, Dpad.Neutral, 0, 0, 0, 0, player).Encode(b);
        return b;
    }

    private static byte[] Mouse(ushort seq, byte player = 0)
    {
        var b = new byte[MousePacket.Size];
        new MousePacket(seq, MouseButtons.Left, 1, 1, 0, player).Encode(b);
        return b;
    }

    private static IPEndPoint From(IPAddress a) => new(a, 50000);

    [Fact]
    public void EmptySlot_AcceptsNothing()
    {
        var seen = new List<int>();
        using var udp = Listener(seen);

        udp.Handle(Pad(1), From(Phone));
        udp.Handle(Mouse(2), From(Phone));
        udp.Handle(Pad(3), From(IPAddress.Loopback));

        Assert.Empty(seen);
    }

    [Fact]
    public void BoundSlot_AcceptsOnlyItsOwner()
    {
        var seen = new List<int>();
        using var udp = Listener(seen);
        udp.Bind(0, Phone);

        udp.Handle(Pad(100), From(Stranger));
        udp.Handle(Mouse(101), From(Stranger));
        udp.Handle(Mouse(102, player: 1), From(Phone)); // slot 1 is empty
        Assert.Empty(seen);

        udp.Handle(Pad(1), From(Phone)); // a stranger's high seq did not poison the slot
        udp.Handle(Mouse(2), From(Phone));
        Assert.Equal(new[] { 0, 0 }, seen);
    }

    [Fact]
    public void BoundSlot_AcceptsIPv4MappedForm()
    {
        var seen = new List<int>();
        using var udp = Listener(seen);
        udp.Bind(0, Phone.MapToIPv6());
        udp.Handle(Pad(1), From(Phone));
        udp.Bind(1, Phone);
        udp.Handle(Pad(1, player: 1), From(Phone.MapToIPv6()));

        Assert.Equal(new[] { 0, 1 }, seen);
    }

    [Fact]
    public void UsbSlot_AcceptsLoopbackOnly_AndCanMoveToWiFi()
    {
        var seen = new List<int>();
        using var udp = Listener(seen);

        udp.Bind(0, IPAddress.Loopback); // USB: control arrived through adb reverse
        udp.Handle(Pad(1), From(IPAddress.Loopback));
        udp.Handle(Pad(2), From(Phone));
        Assert.Single(seen);

        udp.Unbind(0);
        udp.Bind(0, Phone); // same phone, now over Wi-Fi; its counter restarts
        udp.Handle(Pad(0), From(IPAddress.Loopback));
        udp.Handle(Pad(0), From(Phone));
        Assert.Equal(2, seen.Count);
    }

    [Fact]
    public void Unbind_DropsLatePackets()
    {
        var seen = new List<int>();
        using var udp = Listener(seen);
        udp.Bind(0, Phone);
        udp.Handle(Pad(1), From(Phone));
        udp.Unbind(0);
        udp.Handle(Pad(2), From(Phone));

        Assert.Single(seen);
    }

    [Fact]
    public void FailingHandler_DoesNotEscape()
    {
        var calls = 0;
        using var udp = new UdpStateListener(port: 0, address: IPAddress.Loopback);
        udp.StateReceived += (_, _) => { calls++; throw new InvalidOperationException("driver gone"); };
        udp.Bind(0, Phone);

        udp.Handle(Pad(1), From(Phone));
        udp.Handle(Pad(2), From(Phone));

        Assert.Equal(2, calls);
    }
}
