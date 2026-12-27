using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class ConfigTests
{
    private static Dictionary<string, string> Config(params (string Key, string Value)[] values) =>
        values.ToDictionary(v => v.Key, v => v.Value);

    [Fact]
    public void An_address_is_enough_and_the_port_defaults()
    {
        OnvifConfig.TryRead(Config((OnvifConfig.HostKey, " camera.lan ")), out var config, out _).Should().BeTrue();

        (config!.Endpoint.Host, config.Endpoint.Port, config.Endpoint.Username, config.Profile).Should().Be(("camera.lan", 80, null, null));
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://192.0.2.10")]
    [InlineData("192.0.2.10:80")]
    [InlineData("192.0.2.010")]
    [InlineData("192.0.2")]
    [InlineData("0.0.0.0")]
    [InlineData("239.255.255.250")]
    [InlineData("fe80::1%eth0")]
    [InlineData("camera/onvif")]
    public async Task An_address_that_is_not_one_host_is_refused_by_name(string host)
    {
        await using var plugin = new OnvifPlugin(Guid.NewGuid(), Config((OnvifConfig.HostKey, host)), new TestHost());
        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
        plugin.GetHealth().Message.Should().Contain("Host:");
    }

    [Theory]
    [InlineData(OnvifConfig.PortKey, "0")]
    [InlineData(OnvifConfig.PortKey, "http")]
    [InlineData(OnvifConfig.UsernameKey, "operator")]
    [InlineData(OnvifConfig.PasswordKey, "only-a-password")]
    public void A_field_that_cannot_be_used_is_named_without_its_value(string key, string value)
    {
        OnvifConfig.TryRead(Config((OnvifConfig.HostKey, "192.0.2.10"), (key, value)), out _, out var errors).Should().BeFalse();

        errors.Should().ContainSingle().Which.Should().NotContain("only-a-password");
    }

    [Fact]
    public async Task Without_outbound_http_the_plugin_is_off_and_says_why()
    {
        await using var plugin = new OnvifPlugin(Guid.NewGuid(), Config((OnvifConfig.HostKey, "192.0.2.10")), new TestHost(grantHttp: false));
        await plugin.StartAsync(CancellationToken.None);

        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.NotConfigured);
        plugin.GetHealth().Message.Should().Contain("http.outbound");
    }

    [Fact]
    public void The_password_is_stored_as_a_secret() =>
        new OnvifPluginFactory().ConfigurationSchema.Single(f => f.Name == OnvifConfig.PasswordKey)
            .Should().Match<PluginConfigField>(f => f.Sensitive && f.Type == PluginConfigFieldType.Password);
}
