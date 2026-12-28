using Reeve.PluginAbstractions;

namespace Reeve.Plugins.LgThinQ.Tests;

public sealed class InstanceRemovalTests
{
    [Fact]
    public async Task Deleting_the_instance_closes_the_push_connection_and_deregisters_its_client()
    {
        await using var rig = await Rig.StartedAsync("washer");
        rig.Cloud.RegisteredClients.Should().ContainSingle();

        await rig.Plugin.OnInstanceRemovingAsync(CancellationToken.None);

        rig.Cloud.RegisteredClients.Should().BeEmpty();
        rig.Cloud.Calls()[^1].Method.Should().Be("DELETE");
        rig.Ownership.Released.Should().Be(1);
        await rig.Signal.UntilAsync(() => rig.Cloud.Push.ConnectedClient is null, "the push connection closed");
    }

    [Fact]
    public async Task Stopping_the_instance_keeps_its_client()
    {
        await using var rig = await Rig.StartedAsync("washer");

        await rig.Plugin.StopAsync(CancellationToken.None);

        rig.Cloud.RegisteredClients.Should().ContainSingle();
    }

    [Fact]
    public async Task A_repeated_deletion_asks_lg_only_once()
    {
        await using var rig = await Rig.StartedAsync("washer");

        await rig.Plugin.OnInstanceRemovingAsync(CancellationToken.None);
        await rig.Plugin.OnInstanceRemovingAsync(CancellationToken.None);

        rig.Cloud.Calls().Count(call => call.Method == "DELETE").Should().Be(1);
    }

    [Fact]
    public async Task An_instance_that_never_registered_makes_no_call()
    {
        await using var rig = new Rig();

        await rig.Plugin.OnInstanceRemovingAsync(CancellationToken.None);

        rig.Cloud.Calls().Should().BeEmpty();
        rig.Settings.Values.Should().BeEmpty();
    }

    [Theory]
    [InlineData("2000")]
    [InlineData("1202")]
    public async Task A_refused_deregistration_fails_names_what_may_stay_and_can_be_repeated(string code)
    {
        await using var rig = await Rig.StartedAsync("washer");
        rig.Cloud.ErrorFor = call => call.Method == "DELETE" ? code : null;

        var act = () => rig.Plugin.OnInstanceRemovingAsync(CancellationToken.None);

        await act.Should().ThrowAsync<Exception>().WithMessage($"*{code}*");
        rig.Host.Log.Lines.Should().Contain(line => line.Contains("may stay registered", StringComparison.Ordinal));
        rig.Cloud.ErrorFor = _ => null;
        await act.Should().NotThrowAsync();
        rig.Cloud.RegisteredClients.Should().BeEmpty();
    }

    [Fact]
    public async Task The_delete_dialog_names_lg_only_for_an_instance_that_can_run()
    {
        await using var rig = new Rig();
        await using var broken = new Rig();
        broken.Config.Remove(LgThinQConfig.AccessTokenKey);

        rig.Plugin.DescribeInstanceRemoval().Should().Contain("LG");
        broken.Plugin.DescribeInstanceRemoval().Should().BeNull();
    }
}
