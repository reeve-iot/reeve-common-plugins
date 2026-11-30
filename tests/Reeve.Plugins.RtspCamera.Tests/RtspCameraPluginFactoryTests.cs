using System.Reflection;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class RtspCameraPluginFactoryTests
{
    private static readonly RtspCameraPluginFactory Factory = new();

    [Fact]
    public void Plugin_type_id_matches_the_manifest()
    {
        Factory.PluginTypeId.Should().Be("rtsp-camera");
    }

    [Fact]
    public void Declares_the_camera_fields_and_nothing_else()
    {
        Factory.ConfigurationSchema.Select(f => f.Name).Should().BeEquivalentTo(
            CameraConfiguration.CameraNameKey,
            CameraConfiguration.StreamUrlKey,
            CameraConfiguration.UsernameKey,
            CameraConfiguration.PasswordKey,
            CameraConfiguration.OnvifHostKey,
            CameraConfiguration.OnvifPortKey,
            CameraConfiguration.OnvifUsernameKey,
            CameraConfiguration.OnvifPasswordKey);
    }

    [Fact]
    public void Only_the_name_and_the_stream_url_are_required()
    {
        Factory.ConfigurationSchema.Where(f => f.Required).Select(f => f.Name)
            .Should().BeEquivalentTo(CameraConfiguration.CameraNameKey, CameraConfiguration.StreamUrlKey);
    }

    [Fact]
    public void Both_passwords_are_typed_and_marked_sensitive()
    {
        Factory.ConfigurationSchema
            .Where(f => f.Name is CameraConfiguration.PasswordKey or CameraConfiguration.OnvifPasswordKey)
            .Should().HaveCount(2).And.OnlyContain(f => f.Type == PluginConfigFieldType.Password && f.Sensitive);
    }

    [Fact]
    public void Stream_url_and_passwords_are_sensitive()
    {
        Factory.ConfigurationSchema.Where(f => f.Sensitive).Select(f => f.Name)
            .Should().BeEquivalentTo(CameraConfiguration.StreamUrlKey, CameraConfiguration.PasswordKey,
                CameraConfiguration.OnvifPasswordKey);
    }

    [Fact]
    public void Outbound_http_comes_with_a_host_list()
    {
        Factory.RequestedPermissions.Should().Contain(PluginPermissions.HttpOutbound);
        ((IPluginFactory)Factory).RequestedHosts.Should().NotBeEmpty();
    }

    [Fact]
    public void Every_configuration_key_the_reader_accepts_has_a_field_to_type_it_in()
    {
        var readerKeys = typeof(CameraConfiguration)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(f => f.IsLiteral && f.FieldType == typeof(string) && f.Name.EndsWith("Key", StringComparison.Ordinal))
            .Select(f => (string)f.GetRawConstantValue()!)
            .ToList();

        readerKeys.Should().NotBeEmpty("the reflection must actually find the constants");

        var fieldNames = new RtspCameraPluginFactory().ConfigurationSchema.Select(f => f.Name);
        fieldNames.Should().Contain(readerKeys);
    }
}
