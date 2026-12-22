using System.Net.Sockets;

namespace PocketPad.Core;

internal static class AcceptLoop
{
    private const int GiveUpAfter = 10;

    /// <summary>
    /// The next connection. A single failed accept (the peer reset before we got
    /// to it, say) is skipped; a listener that only fails is a real fault and
    /// throws, so the app can tell the user.
    /// </summary>
    public static async Task<TcpClient> NextAsync(TcpListener listener, CancellationToken ct)
    {
        for (int failures = 1; ; failures++)
        {
            try
            {
                return await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (SocketException) when (failures < GiveUpAfter && !ct.IsCancellationRequested)
            {
                await Task.Delay(100, ct).ConfigureAwait(false);
            }
        }
    }
}
