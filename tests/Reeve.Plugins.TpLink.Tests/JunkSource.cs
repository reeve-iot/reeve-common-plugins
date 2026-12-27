using System.Net;
using System.Net.Sockets;

namespace Reeve.Plugins.TpLink.Tests;

internal sealed class JunkSource : IAsyncDisposable
{
    private readonly UdpClient client;
    private readonly int perProbe;
    private readonly TaskCompletionSource sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Task loop;
    private int probes;

    public JunkSource(IPAddress address, int perProbe)
    {
        Address = address;
        this.perProbe = perProbe;
        client = new UdpClient(new IPEndPoint(address, 20002));
        loop = AnswerAsync();
    }

    public IPAddress Address { get; }

    public Task Sent => sent.Task;

    public int Probes => Volatile.Read(ref probes);

    public bool IsQuiet { get; set; }

    private async Task AnswerAsync()
    {
        try
        {
            while (true)
            {
                var probe = await client.ReceiveAsync();
                if (IsQuiet)
                {
                    continue;
                }

                for (var i = 0; i < perProbe; i++)
                {
                    await client.SendAsync(new byte[] { 1, 2, 3 }, probe.RemoteEndPoint);
                }

                Interlocked.Increment(ref probes);
                sent.TrySetResult();
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or SocketException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        client.Dispose();
        await loop;
    }
}
