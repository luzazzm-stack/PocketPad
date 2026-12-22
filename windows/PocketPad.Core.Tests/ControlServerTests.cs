using System.Net;
using System.Net.Sockets;
using System.Text;
using PocketPad.Core;
using Xunit;

namespace PocketPad.Core.Tests;

/// <summary>The control channel on an ephemeral loopback port; no driver involved.</summary>
public class ControlServerTests
{
    private const string Token = "0123456789abcdef";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);

    private sealed class Server : IDisposable
    {
        private readonly CancellationTokenSource _cts = new();
        public ControlServer Control { get; }

        public Server(ControlServer control)
        {
            Control = control;
            _ = control.RunAsync(_cts.Token);
        }

        public async Task<Client> ConnectAsync()
        {
            var tcp = new TcpClient();
            await tcp.ConnectAsync(IPAddress.Loopback, Control.Port);
            return new Client(tcp);
        }

        public void Dispose()
        {
            _cts.Cancel();
            Control.Dispose();
        }
    }

    private sealed class Client(TcpClient tcp) : IDisposable
    {
        private readonly StreamReader _reader = new(tcp.GetStream(), Encoding.UTF8);

        public Task SendAsync(string text) =>
            tcp.GetStream().WriteAsync(Encoding.UTF8.GetBytes(text)).AsTask();

        public Task HelloAsync() =>
            SendAsync($"{{\"t\":\"hello\",\"v\":1,\"name\":\"test\",\"token\":\"{Token}\"}}\n");

        /// <summary>The next reply, or null once the server has closed the connection.</summary>
        public async Task<string?> ReadAsync()
        {
            try { return await _reader.ReadLineAsync().WaitAsync(Patience); }
            catch (IOException) { return null; } // closed with a reset
        }

        public void Dispose() => tcp.Dispose();
    }

    private static Server Start(TimeSpan? handshake = null) => new(
        new ControlServer(Token, port: 0, address: IPAddress.Loopback)
        {
            HandshakeTimeout = handshake ?? TimeSpan.FromSeconds(5),
        });

    [Fact]
    public async Task Hello_IsWelcomed_AndPingAnswered()
    {
        using var server = Start();
        using var client = await server.ConnectAsync();

        await client.HelloAsync();
        Assert.Contains("\"welcome\"", await client.ReadAsync());
        await client.SendAsync("{\"t\":\"ping\",\"id\":7,\"ts\":1}\n");
        Assert.Contains("\"pong\"", await client.ReadAsync());
    }

    [Fact]
    public async Task EndlessLine_IsCutOff()
    {
        using var server = Start(handshake: TimeSpan.FromMinutes(5));
        using var client = await server.ConnectAsync();

        await client.SendAsync(new string('a', 5000)); // no newline, ever

        Assert.Null(await client.ReadAsync());
    }

    [Fact]
    public async Task SilentConnection_IsClosed()
    {
        using var server = Start(handshake: TimeSpan.FromMilliseconds(300));
        using var client = await server.ConnectAsync();

        Assert.Null(await client.ReadAsync());
    }

    [Fact]
    public void PendingConnections_AreCapped_ButNotForUsb()
    {
        using var server = Start();
        var control = server.Control;
        var one = IPAddress.Parse("192.168.1.66");

        for (int i = 0; i < 4; i++) Assert.True(control.TryAdmit(one));
        Assert.False(control.TryAdmit(one));
        Assert.True(control.TryAdmit(IPAddress.Parse("192.168.1.50"))); // others still get in
        control.Release(one);
        Assert.True(control.TryAdmit(one));

        for (int i = 0; i < 40; i++) control.TryAdmit(IPAddress.Parse($"10.0.0.{i + 1}"));
        Assert.False(control.TryAdmit(IPAddress.Parse("10.0.1.1")));
        Assert.True(control.TryAdmit(IPAddress.Loopback));
    }
}
