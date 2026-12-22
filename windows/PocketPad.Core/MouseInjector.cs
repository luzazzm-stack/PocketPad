using System.Runtime.InteropServices;

namespace PocketPad.Core;

/// <summary>
/// Turns trackpad packets into real Windows mouse input via SendInput —
/// the same path a physical mouse driver uses, so every app accepts it.
/// Buttons are level-triggered on the wire, so we emit down/up on transitions.
///
/// There is one Windows mouse and up to four phones: a button is down while any
/// player holds it, so an idle phone's "nothing held" packets cannot undo
/// another's drag. Thread-safe.
/// </summary>
public sealed class MouseInjector
{
    internal readonly record struct Event(int Dx, int Dy, int Data, uint Flags);

    private readonly MouseButtons[] _held = new MouseButtons[StatePacket.MaxPlayers];
    private MouseButtons _sent = MouseButtons.None;
    private readonly object _lock = new();
    private readonly Action<List<Event>> _send;

    public MouseInjector() : this(SendToWindows) { }

    internal MouseInjector(Action<List<Event>> send) => _send = send;

    public void Apply(MousePacket p)
    {
        lock (_lock)
        {
            var events = new List<Event>(5);

            if (p.Dx != 0 || p.Dy != 0)
                events.Add(new Event(p.Dx, p.Dy, 0, MOUSEEVENTF_MOVE));

            _held[p.Player] = p.Buttons;
            AddTransitions(events);

            if (p.Wheel != 0)
                events.Add(new Event(0, 0, p.Wheel * WHEEL_DELTA, MOUSEEVENTF_WHEEL));

            if (events.Count > 0) _send(events);
        }
    }

    /// <summary>Release what one player still holds (call when that phone leaves).</summary>
    public void Release(int player)
    {
        lock (_lock)
        {
            _held[player] = MouseButtons.None;
            var events = new List<Event>(3);
            AddTransitions(events);
            if (events.Count > 0) _send(events);
        }
    }

    /// <summary>Release everything (call on quit).</summary>
    public void ReleaseAll()
    {
        for (int i = 0; i < _held.Length; i++) Release(i);
    }

    private void AddTransitions(List<Event> events)
    {
        var now = MouseButtons.None;
        foreach (var held in _held) now |= held;

        void Add(MouseButtons bit, uint down, uint up)
        {
            if (now.HasFlag(bit) == _sent.HasFlag(bit)) return;
            events.Add(new Event(0, 0, 0, now.HasFlag(bit) ? down : up));
        }

        Add(MouseButtons.Left, MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_LEFTUP);
        Add(MouseButtons.Right, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_RIGHTUP);
        Add(MouseButtons.Middle, MOUSEEVENTF_MIDDLEDOWN, MOUSEEVENTF_MIDDLEUP);
        _sent = now;
    }

    private static void SendToWindows(List<Event> events)
    {
        var inputs = events.Select(e => new INPUT
        {
            type = INPUT_MOUSE,
            mi = new MOUSEINPUT { dx = e.Dx, dy = e.Dy, mouseData = e.Data, dwFlags = e.Flags },
        }).ToArray();
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private const uint INPUT_MOUSE = 0;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
    private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const int WHEEL_DELTA = 120;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, INPUT[] inputs, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public MOUSEINPUT mi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public int mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }
}
