using AwesomeAssertions;
using Reeve.Plugins.Nut.Protocol;

namespace Reeve.Plugins.Nut.Tests;

public sealed class FakeUpsdTests : IDisposable
{
    private readonly CancellationTokenSource testTimeout = new(TimeSpan.FromSeconds(30));

    public void Dispose() => testTimeout.Dispose();

    private CancellationToken TestToken() => testTimeout.Token;

    [Fact]
    public async Task Mutating_while_a_client_polls_never_drops_the_connection()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = new() { ["a"] = "0" } });
        await using var connection = await NutTcpConnection.ConnectAsync("127.0.0.1", fake.Port, TimeSpan.FromSeconds(5), TestToken());

        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 500; i++)
            {
                fake.Mutate(u => u["ups1"][$"k{i % 50}"] = i.ToString());
            }
        });
        for (var i = 0; i < 100; i++)
        {
            await connection.ListVarsAsync("ups1", TestToken());
        }

        await writer;
        fake.ConnectionCount.Should().Be(1);
    }

    [Fact]
    public async Task Upses_getter_returns_a_copy_that_Mutate_does_not_change()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = new() { ["a"] = "1" } });
        var before = fake.Upses;

        fake.Mutate(u => u["ups1"]["a"] = "2");

        before["ups1"]["a"].Should().Be("1");
        fake.Upses["ups1"]["a"].Should().Be("2");
    }

    [Fact]
    public async Task Unexpected_handler_fault_is_rethrown_by_DisposeAsync()
    {
        await using var fake = new FakeUpsd { RawReply = _ => throw new InvalidOperationException("boom") };
        await using (var connection = await NutTcpConnection.ConnectAsync("127.0.0.1", fake.Port, TimeSpan.FromSeconds(5), TestToken()))
        {
            var act = () => connection.ListUpsAsync(TestToken());
            await act.Should().ThrowAsync<Exception>();
        }

        var dispose = async () => await fake.DisposeAsync();

        (await dispose.Should().ThrowAsync<AggregateException>()).Which.InnerExceptions
            .Should().ContainSingle(e => e is InvalidOperationException);
    }

    [Fact]
    public async Task Client_reset_is_not_a_fault()
    {
        await using var fake = new FakeUpsd(new() { ["ups1"] = new() });
        await using var connection = await NutTcpConnection.ConnectAsync("127.0.0.1", fake.Port, TimeSpan.FromSeconds(5), TestToken());
        await connection.ListUpsAsync(TestToken());
        await fake.DropClientsAsync();

        var dispose = async () => await fake.DisposeAsync();

        await dispose.Should().NotThrowAsync();
    }
}
