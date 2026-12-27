using System.Net.WebSockets;
using AwesomeAssertions;
using Reeve.Plugins.SamsungTv.Scenarios;
using Xunit;
using static Reeve.Plugins.SamsungTv.Scenarios.SamsungTvTestHost;

namespace Reeve.Plugins.SamsungTv.Tests;

public sealed class SamsungTvConnectionTests(InProcessTv tv) : IClassFixture<InProcessTv>
{
    private const string DeviceId = "uuid:6a1c2f0e-5b1d-4c3a-9d2e-0123456789ab";

    [Fact]
    public async Task A_TV_that_vanishes_without_closing_its_connection_is_noticed()
    {
        await tv.StartTestAsync();
        await tv.SetAsync(Settings(("reports_power_state", false), ("deaf", true), ("apps_supported", false)));
        var config = await PairAsync(tv);
        using var host = Host();
        await using var plugin = Plugin(
            tv, config, host, appListWait: TimeSpan.Zero, keepAlive: TimeSpan.FromMilliseconds(100));
        await plugin.StartAsync(CancellationToken.None);
        await plugin.RefreshAsync(CancellationToken.None);
        LastState(host).IsOn.Should().BeTrue();

        await plugin.WhenChannelClosedAsync().WaitAsync(TimeSpan.FromSeconds(30));

        (await plugin.CollectAsync(CancellationToken.None))["channelOpen"].Should().Be(false);
    }

    [Fact]
    public async Task A_connection_that_breaks_while_a_key_is_sent_fails_the_command_and_the_next_one_reconnects()
    {
        await tv.StartTestAsync();
        var config = await PairAsync(tv);
        using var host = Host();
        BreakingSocket? first = null;
        await using var plugin = Plugin(
            tv, config, host, wrapSocket: socket => first is null ? first = new BreakingSocket(socket) : socket);
        await plugin.StartAsync(CancellationToken.None);
        await plugin.RefreshAsync(CancellationToken.None);
        first!.Broken = true;

        var key = () => plugin.SendDeviceCommandAsync(DeviceId, "sendKey", """{"key":"KEY_1"}""", CancellationToken.None);
        await key.Should().ThrowAsync<InvalidOperationException>().WithMessage("*may not have arrived*");
        await plugin.SendDeviceCommandAsync(DeviceId, "sendKey", """{"key":"KEY_2"}""", CancellationToken.None);

        (await tv.KeysAsync(1)).Should().Equal("Click:KEY_2");
    }

    private sealed class BreakingSocket(WebSocket inner) : WebSocket
    {
        public bool Broken { get; set; }

        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
        public override string? CloseStatusDescription => inner.CloseStatusDescription;
        public override WebSocketState State => inner.State;
        public override string? SubProtocol => inner.SubProtocol;
        public override void Abort() => inner.Abort();
        public override void Dispose() => inner.Dispose();

        public override Task CloseAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseAsync(closeStatus, statusDescription, cancellationToken);

        public override Task CloseOutputAsync(WebSocketCloseStatus closeStatus, string? statusDescription, CancellationToken cancellationToken) =>
            inner.CloseOutputAsync(closeStatus, statusDescription, cancellationToken);

        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken cancellationToken) =>
            inner.ReceiveAsync(buffer, cancellationToken);

        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType messageType, bool endOfMessage, CancellationToken cancellationToken) =>
            Broken
                ? Task.FromException(new WebSocketException(WebSocketError.ConnectionClosedPrematurely))
                : inner.SendAsync(buffer, messageType, endOfMessage, cancellationToken);
    }
}
