using System.Net;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.Plugins.DLNA.Tests;
using Xunit;

namespace Reeve.Plugins.DenonAvr.Tests;

public class DenonAvrTelnetTests
{
    private static readonly TimeSpan Reconnect = TimeSpan.FromSeconds(7);
    private static readonly TimeSpan Idle = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData("MV45|5\r", 1)]
    [InlineData("P|W|O|N|\r", 1)]
    [InlineData("MV45\rSIBD\r|MUON\r", 3)]
    [InlineData("MV45", 0)]
    [InlineData("NSE0Now Playing\rNSE1Song\rNSE2Band\rNSE5 0:01 10%\r|NSE5 0:02 11%\rNSE1Song\rNSE1Next\r", 4)]
    [InlineData("PWON\rPWON\rPWSTANDBY\r", 2)]
    public async Task Only_news_asks_for_a_reading_however_the_lines_arrive(string pieces, int readings)
    {
        (await ReadingsAskedAsync(pieces.Split('|'))).Should().Be(readings);
    }

    [Fact]
    public async Task An_overlong_line_is_cut_and_the_next_one_is_read()
    {
        (await ReadingsAskedAsync(new string('X', 5000), "MV45\r")).Should().Be(0);
        (await ReadingsAskedAsync(new string('X', 5000), "\rMV45\r")).Should().Be(1);
    }

    [Fact]
    public async Task A_silent_connection_is_asked_and_replaced_when_it_does_not_answer()
    {
        var clock = new ManualTimeProvider();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var stop = new CancellationTokenSource();
        var listener = new DenonAvrTelnetListener(
            "127.0.0.1", ((IPEndPoint)server.LocalEndpoint).Port, () => { }, NullLogger.Instance, clock)
        {
            IdleInterval = Idle,
            ReconnectInterval = TimeSpan.Zero,
        };
        var run = listener.RunAsync(stop.Token);
        using var first = await server.AcceptTcpClientAsync();

        await SilenceAsync(clock);
        await ReceivePowerQueryAsync(first);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + Idle);
        var half = Idle / 2;
        clock.Advance(half);
        await first.GetStream().WriteAsync(Encoding.ASCII.GetBytes("PWON\r"));
        await SilenceAsync(clock);
        await ReceivePowerQueryAsync(first);
        listener.Connected.Should().BeTrue();
        await SilenceAsync(clock);

        using var second = await server.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(30));
        await stop.CancelAsync();
        await run;
    }

    private static async Task SilenceAsync(ManualTimeProvider clock)
    {
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + Idle);
        clock.Advance(Idle);
    }

    private static async Task ReceivePowerQueryAsync(TcpClient connection)
    {
        var query = new byte[4];
        await connection.GetStream().ReadExactlyAsync(query).AsTask().WaitAsync(TimeSpan.FromSeconds(30));
        Encoding.ASCII.GetString(query).Should().Be("PW?\r");
    }

    private static async Task<int> ReadingsAskedAsync(params string[] pieces)
    {
        var clock = new ManualTimeProvider();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        using var stop = new CancellationTokenSource();
        var asked = 0;
        var listener = new DenonAvrTelnetListener(
            "127.0.0.1", ((IPEndPoint)server.LocalEndpoint).Port, () => Interlocked.Increment(ref asked), NullLogger.Instance, clock)
        {
            ReconnectInterval = Reconnect,
        };
        var run = listener.RunAsync(stop.Token);
        using (var connection = await server.AcceptTcpClientAsync())
        {
            connection.NoDelay = true;
            foreach (var piece in pieces) await connection.GetStream().WriteAsync(Encoding.ASCII.GetBytes(piece));
        }

        await clock.WhenArmedAtAsync(clock.GetUtcNow() + Reconnect);
        await stop.CancelAsync();
        await run;
        return asked - 1;
    }
}
