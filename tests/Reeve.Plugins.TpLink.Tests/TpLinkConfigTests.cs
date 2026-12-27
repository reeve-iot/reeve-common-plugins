using AwesomeAssertions;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.TpLink.Tests;

public sealed class TpLinkConfigTests
{
    private static TpLinkConfig Parse(params (string Key, string Value)[] entries) =>
        TpLinkConfig.Parse(entries.ToDictionary(entry => entry.Key, entry => entry.Value), new RecordingLogger());

    [Fact]
    public void An_empty_configuration_searches_for_old_kasa_devices()
    {
        var config = Parse();

        config.Account.Should().BeNull();
        config.Searches.Should().BeTrue();
        config.AllowsOldTapoLogin.Should().BeFalse();
    }

    [Theory]
    [InlineData(TpLinkConfig.EmailKey)]
    [InlineData(TpLinkConfig.PasswordKey)]
    public void Half_an_account_is_refused(string key) =>
        FluentActions.Invoking(() => Parse((key, "value"))).Should().Throw<ArgumentException>().WithMessage("*both*");

    [Theory]
    [InlineData("010.0.0.1")]
    [InlineData("192.0.2.300")]
    [InlineData("203.0.113")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("0.0.0.0")]
    [InlineData("http://plug.example")]
    [InlineData("192.0.2.1:80")]
    [InlineData("192.0.2.1,plug example")]
    [InlineData("2001:db8::1")]
    public void An_address_that_is_not_one_device_is_refused_without_repeating_it(string address) =>
        FluentActions.Invoking(() => Parse((TpLinkConfig.AddressesKey, address)))
            .Should().Throw<ArgumentException>().Which.Message.Should().Contain("position").And.NotContain(address);

    [Fact]
    public void Listed_mode_needs_an_address() =>
        FluentActions.Invoking(() => Parse((TpLinkConfig.DiscoveryModeKey, TpLinkConfig.DiscoveryModeListed)))
            .Should().Throw<ArgumentException>().WithMessage("*at least one device address*");

    [Fact]
    public void Addresses_and_host_names_are_accepted_once_each() =>
        Parse((TpLinkConfig.AddressesKey, "192.0.2.30, plug.example,192.0.2.30")).Addresses.Should().Equal("192.0.2.30", "plug.example");

    [Fact]
    public void A_too_eager_poll_is_raised_and_an_impossible_one_refused()
    {
        Parse((TpLinkConfig.PollIntervalKey, "1")).PollInterval.Should().Be(TimeSpan.FromSeconds(5));
        FluentActions.Invoking(() => Parse((TpLinkConfig.PollIntervalKey, "0"))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => Parse((TpLinkConfig.PollIntervalKey, "soon"))).Should().Throw<ArgumentException>();
    }

    [Fact]
    public async Task A_wrong_configuration_is_reported_and_refuses_commands()
    {
        await using var rig = new Rig([], config => config[TpLinkConfig.AddressesKey] = "nonsense address");
        await rig.StartAsync();

        rig.Plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
        await rig.Plugin.Invoking(plugin => plugin.SendDeviceCommandAsync(
                "tplink-020000000000", new(Contracts.Devices.Canonical.DeviceType.Outlet, [Rig.Socket(1, true)]), CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>().WithMessage("*not running*");
    }
}
