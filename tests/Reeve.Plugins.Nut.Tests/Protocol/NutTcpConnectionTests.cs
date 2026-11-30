using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using AwesomeAssertions;
using Reeve.Plugins.Nut.Protocol;

namespace Reeve.Plugins.Nut.Tests.Protocol;

public sealed class NutTcpConnectionTests : IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly CancellationTokenSource testTimeout = new(TimeSpan.FromSeconds(30));

    public void Dispose() => testTimeout.Dispose();

    private CancellationToken TestToken() => testTimeout.Token;

    private static Dictionary<string, string> Vars(params (string Name, string Value)[] vars) =>
        vars.ToDictionary(v => v.Name, v => v.Value);

    private Task<NutTcpConnection> Connect(FakeUpsd fake, TimeSpan? timeout = null) =>
        NutTcpConnection.ConnectAsync("127.0.0.1", fake.Port, timeout ?? RequestTimeout, TestToken());

    [Fact]
    public async Task ListUps_returns_names()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars(), ["ups2"] = Vars() });
        await using var connection = await Connect(fake);

        var names = await connection.ListUpsAsync(TestToken());

        names.Should().Equal("ups1", "ups2");
    }

    [Fact]
    public async Task ListVars_returns_all_variables()
    {
        var vars = Vars(("ups.status", "OL CHRG"), ("device.model", "say \"hi\" \\ ok"), ("ups.mfr", ""));
        await using var fake = new FakeUpsd(new() { ["ups1"] = vars });
        await using var connection = await Connect(fake);

        var result = await connection.ListVarsAsync("ups1", TestToken());

        result.Should().BeEquivalentTo(vars);
    }

    [Fact]
    public async Task ListVars_on_unknown_ups_throws_NutErrorException_with_code()
    {
        await using var fake = new FakeUpsd();
        await using var connection = await Connect(fake);

        var act = () => connection.ListVarsAsync("nope", TestToken());

        (await act.Should().ThrowExactlyAsync<NutErrorException>()).Which.Code.Should().Be("UNKNOWN-UPS");
    }

    [Fact]
    public async Task Stale_throws_DATA_STALE()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars(("a", "b")) }) { Stale = true };
        await using var connection = await Connect(fake);

        var act = () => connection.ListVarsAsync("ups1", TestToken());

        (await act.Should().ThrowExactlyAsync<NutErrorException>()).Which.Code.Should().Be("DATA-STALE");
    }

    [Fact]
    public async Task Connection_stays_usable_after_an_ERR_reply()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars(("a", "b")) }) { NextVarError = "DRIVER-NOT-CONNECTED" };
        await using var connection = await Connect(fake);

        var first = () => connection.ListVarsAsync("ups1", TestToken());
        await first.Should().ThrowExactlyAsync<NutErrorException>();
        var second = await connection.ListVarsAsync("ups1", TestToken());

        second.Should().Contain("a", "b");
        fake.ConnectionCount.Should().Be(1);
    }

    [Fact]
    public async Task Line_over_4096_bytes_throws_NutProtocolException()
    {
        await using var fake = new FakeUpsd { RawReply = _ => new string('x', 5000) + "\n" };
        await using var connection = await Connect(fake);

        var act = () => connection.ListVarsAsync("ups1", TestToken());

        await act.Should().ThrowExactlyAsync<NutProtocolException>();
    }

    [Fact]
    public async Task More_than_1024_variables_throws_NutProtocolException()
    {
        var vars = Enumerable.Range(0, NutTcpConnection.MaxVariables + 1).ToDictionary(i => $"v{i}", i => i.ToString());
        await using var fake = new FakeUpsd(new() { ["ups1"] = vars });
        await using var connection = await Connect(fake);

        var act = () => connection.ListVarsAsync("ups1", TestToken());

        await act.Should().ThrowExactlyAsync<NutProtocolException>();
    }

    [Fact]
    public async Task Exactly_1024_variables_are_accepted()
    {
        var vars = Enumerable.Range(0, NutTcpConnection.MaxVariables).ToDictionary(i => $"v{i}", i => i.ToString());
        await using var fake = new FakeUpsd(new() { ["ups1"] = vars });
        await using var connection = await Connect(fake);

        var result = await connection.ListVarsAsync("ups1", TestToken());

        result.Should().HaveCount(NutTcpConnection.MaxVariables);
    }

    [Fact]
    public async Task Missing_END_times_out()
    {
        await using var fake = new FakeUpsd { Silent = true };
        await using var connection = await Connect(fake);
        connection.RequestTimeout = TimeSpan.FromMilliseconds(200);

        var stopwatch = Stopwatch.StartNew();
        var act = () => connection.ListUpsAsync(TestToken());

        await act.Should().ThrowExactlyAsync<TimeoutException>();
        stopwatch.Elapsed.Should().BeLessThan(RequestTimeout);
    }

    [Fact]
    public async Task Reply_that_stops_before_END_times_out()
    {
        await using var fake = new FakeUpsd { RawReply = _ => "BEGIN LIST VAR ups1\nVAR ups1 a \"b\"\n" };
        await using var connection = await Connect(fake);
        connection.RequestTimeout = TimeSpan.FromMilliseconds(200);

        var act = () => connection.ListVarsAsync("ups1", TestToken());

        await act.Should().ThrowExactlyAsync<TimeoutException>();
    }

    [Fact]
    public async Task Server_closing_mid_reply_throws_IOException()
    {
        await using var fake = new FakeUpsd { RawReply = _ => "BEGIN LIST VAR ups1\n", CloseAfterRawReply = true };
        await using var connection = await Connect(fake);

        var act = () => connection.ListVarsAsync("ups1", TestToken());

        await act.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task Reset_connection_throws_IOException_from_the_socket()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars(("a", "b")) });
        await using var connection = await Connect(fake);
        await connection.ListUpsAsync(TestToken());

        await fake.DropClientsAsync();
        var act = () => connection.ListVarsAsync("ups1", TestToken());

        (await act.Should().ThrowExactlyAsync<IOException>()).Which.InnerException.Should().BeOfType<SocketException>();
    }

    [Fact]
    public async Task Timeout_keeps_the_cancellation_as_its_cause()
    {
        await using var fake = new FakeUpsd { Silent = true };
        await using var connection = await Connect(fake);
        connection.RequestTimeout = TimeSpan.FromMilliseconds(200);

        var act = () => connection.ListUpsAsync(TestToken());

        (await act.Should().ThrowExactlyAsync<TimeoutException>()).Which.InnerException
            .Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public async Task Utf8_values_are_decoded_as_UTF8()
    {
        const string model = "Café UPS — 900 W ü";
        var wire = Encoding.Latin1.GetString(Encoding.UTF8.GetBytes(model));
        await using var fake = new FakeUpsd { RawReply = _ => $"BEGIN LIST VAR ups1\nVAR ups1 device.model \"{wire}\"\nEND LIST VAR ups1\n" };
        await using var connection = await Connect(fake);

        var result = await connection.ListVarsAsync("ups1", TestToken());

        result["device.model"].Should().Be(model);
    }

    [Fact]
    public async Task Bytes_that_are_not_UTF8_are_decoded_as_Latin1()
    {
        const string model = "Onduleur \u00e9t\u00e9";
        await using var fake = new FakeUpsd { RawReply = _ => $"BEGIN LIST VAR ups1\nVAR ups1 device.model \"{model}\"\nEND LIST VAR ups1\n" };
        await using var connection = await Connect(fake);

        var result = await connection.ListVarsAsync("ups1", TestToken());

        result["device.model"].Should().Be(model);
    }

    [Fact]
    public async Task Unexpected_first_line_throws_NutProtocolException()
    {
        await using var fake = new FakeUpsd { RawReply = _ => "HELLO\n" };
        await using var connection = await Connect(fake);

        var act = () => connection.ListUpsAsync(TestToken());

        await act.Should().ThrowExactlyAsync<NutProtocolException>();
    }

    [Fact]
    public async Task Malformed_VAR_line_throws_NutProtocolException()
    {
        await using var fake = new FakeUpsd { RawReply = _ => "BEGIN LIST VAR ups1\nVAR ups1 a\nEND LIST VAR ups1\n" };
        await using var connection = await Connect(fake);

        var act = () => connection.ListVarsAsync("ups1", TestToken());

        await act.Should().ThrowExactlyAsync<NutProtocolException>();
    }

    [Fact]
    public async Task Connection_is_unusable_after_a_failed_request()
    {
        await using var fake = new FakeUpsd { RawReply = _ => "HELLO\n" };
        await using var connection = await Connect(fake);
        var first = () => connection.ListUpsAsync(TestToken());
        await first.Should().ThrowExactlyAsync<NutProtocolException>();

        var second = () => connection.ListUpsAsync(TestToken());

        await second.Should().ThrowAsync<IOException>();
    }

    [Fact]
    public async Task Concurrent_requests_are_answered_one_at_a_time()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = Vars(("a", "b")) });
        await using var connection = await Connect(fake);

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => connection.ListVarsAsync("ups1", TestToken())));

        results.Should().NotBeEmpty().And.OnlyContain(r => r["a"] == "b");
    }

    [Fact]
    public async Task Cancelling_the_caller_token_is_not_reported_as_a_timeout()
    {
        await using var fake = new FakeUpsd { Silent = true };
        await using var connection = await Connect(fake);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));

        var act = () => connection.ListUpsAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Connect_to_a_closed_port_throws()
    {
        int port;
        await using (var fake = new FakeUpsd())
        {
            port = fake.Port;
        }

        var act = () => NutTcpConnection.ConnectAsync("127.0.0.1", port, RequestTimeout, TestToken());

        await act.Should().ThrowAsync<IOException>();
    }
}
