using System.Net.Sockets;
using PocketPad.Core;
using Xunit;

namespace PocketPad.Core.Tests;

public class SupervisionTests
{
    private static async Task UntilStopped(CancellationToken ct)
    {
        try { await Task.Delay(Timeout.Infinite, ct); }
        catch (OperationCanceledException) { }
    }

    [Fact]
    public async Task OneDeadLoop_StopsTheRest_AndIsReported()
    {
        using var stop = new CancellationTokenSource();
        var healthy = UntilStopped(stop.Token);
        var dead = Task.FromException(new SocketException());

        await Assert.ThrowsAsync<SocketException>(() =>
            LinkSession.StopAllOnFirstFault(stop, healthy, dead).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(stop.IsCancellationRequested);
    }

    [Fact]
    public async Task LoopThatJustEnds_IsNotAFault()
    {
        using var stop = new CancellationTokenSource();
        var all = LinkSession.StopAllOnFirstFault(stop, Task.CompletedTask, UntilStopped(stop.Token));

        Assert.False(all.IsCompleted);
        Assert.False(stop.IsCancellationRequested);
        stop.Cancel();
        await all.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
