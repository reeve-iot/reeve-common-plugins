using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.RtspCamera.Tests;

public class RtspCameraPluginRegistrationTests
{
    private static readonly System.Reflection.Assembly PluginAssembly = typeof(RtspCameraPluginFactory).Assembly;

    private static IReadOnlyList<Type> ConcreteImplementationsOf<T>() =>
        PluginAssembly.GetTypes()
            .Where(t => !t.IsAbstract && !t.IsInterface && typeof(T).IsAssignableFrom(t))
            .ToList();

    [Fact]
    public void The_assembly_exports_a_plugin_registration()
    {
        ConcreteImplementationsOf<IPluginRegistration>().Should().NotBeEmpty(
            "the host resolves a plugin's factories through IPluginRegistration; an assembly without one is "
            + "refused at install and contributes no plugin type at boot");
    }

    [Fact]
    public void Every_exported_factory_is_reachable_through_the_registration()
    {
        var registrations = ConcreteImplementationsOf<IPluginRegistration>()
            .Select(t => (IPluginRegistration)Activator.CreateInstance(t)!)
            .ToList();

        var exported = registrations
            .SelectMany(r => r.GetPluginFactories())
            .Select(f => f.GetType())
            .ToHashSet();

        var declared = ConcreteImplementationsOf<IPluginFactory>().ToHashSet();

        exported.Should().BeEquivalentTo(declared,
            "a factory this assembly defines but does not export is invisible to the host, and one that is "
            + "exported without being defined here cannot happen — the two sets must match exactly");
    }

    [Fact]
    public void The_registration_exports_the_camera_plugin_type()
    {
        var registration = ConcreteImplementationsOf<IPluginRegistration>()
            .Select(t => (IPluginRegistration)Activator.CreateInstance(t)!)
            .Single();

        registration.GetPluginFactories().Select(f => f.PluginTypeId)
            .Should().ContainSingle().Which.Should().Be("rtsp-camera");
    }
}
