using PocketPad.Core;
using Xunit;

namespace PocketPad.Core.Tests;

/// <summary>Button bookkeeping across phones. Events are captured, never sent to Windows.</summary>
public class MouseInjectorTests
{
    private const uint LeftDown = 0x0002, LeftUp = 0x0004, RightDown = 0x0008, RightUp = 0x0010;

    private readonly List<uint> _sent = new();
    private readonly MouseInjector _mouse;

    public MouseInjectorTests() =>
        _mouse = new MouseInjector(events => _sent.AddRange(events.Select(e => e.Flags)));

    private void Packet(byte player, MouseButtons buttons) =>
        _mouse.Apply(new MousePacket(0, buttons, 0, 0, 0, player));

    [Fact]
    public void IdlePhone_DoesNotUndoAnothersDrag()
    {
        for (int i = 0; i < 5; i++)
        {
            Packet(0, MouseButtons.Left);
            Packet(1, MouseButtons.None);
        }

        Assert.Equal(new[] { LeftDown }, _sent);
    }

    [Fact]
    public void Button_LiftsWhenTheLastHolderLetsGo()
    {
        Packet(0, MouseButtons.Left);
        Packet(1, MouseButtons.Left);
        Packet(0, MouseButtons.None);
        Assert.Equal(new[] { LeftDown }, _sent);

        Packet(1, MouseButtons.None);
        Assert.Equal(new[] { LeftDown, LeftUp }, _sent);
    }

    [Fact]
    public void LeavingPlayer_ReleasesOnlyTheirOwnButtons()
    {
        Packet(0, MouseButtons.Left);
        Packet(1, MouseButtons.Right);
        _mouse.Release(1);
        Assert.Equal(new[] { LeftDown, RightDown, RightUp }, _sent);

        _mouse.ReleaseAll();
        Assert.Equal(new[] { LeftDown, RightDown, RightUp, LeftUp }, _sent);
    }
}
