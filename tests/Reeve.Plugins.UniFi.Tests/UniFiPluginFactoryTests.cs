using AwesomeAssertions;
using Reeve.Plugins.UniFi;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.UniFi.Tests;

public sealed class UniFiPluginFactoryTests
{
    [Fact]
    public void PluginTypeId_is_unifi()
    {
        new UniFiPluginFactory().PluginTypeId.Should().Be("unifi");
    }

    [Fact]
    public void Category_is_Input()
    {
        new UniFiPluginFactory().Category.Should().Be(PluginCategory.Input);
    }

    [Fact]
    public void RequestedPermissions_is_HttpOutbound_only()
    {
        new UniFiPluginFactory().RequestedPermissions
            .Should().Equal(PluginPermissions.HttpOutbound);
    }

    [Fact]
    public void Registration_exposes_the_factory()
    {
        new UniFiPluginRegistration().GetPluginFactories()
            .Should().ContainSingle(f => f.PluginTypeId == "unifi");
    }

    [Fact]
    public void ConfigurationSchema_has_expected_fields()
    {
        var schema = new UniFiPluginFactory().ConfigurationSchema;

        schema.Should().Contain(f => f.Name == "ControllerUrl");
        schema.Should().Contain(f => f.Name == "ApiKey" && f.Sensitive);
        schema.Should().Contain(f => f.Name == "Site");
        schema.Should().Contain(f => f.Name == "PinnedCertSha256");
    }

    [Fact]
    public void ConfigurationSchema_has_no_VerifyTls_field()
    {
        new UniFiPluginFactory().ConfigurationSchema
            .Should().NotContain(f => f.Name == "VerifyTls");
    }
}
