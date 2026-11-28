using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.ObjectStorage;

namespace Reeve.Plugins.ESPHome.Tests;

internal static class TestStorage
{
    public static InMemoryObjectStorage AttachInMemory(IPluginHostServices host)
    {
        var storage = new InMemoryObjectStorage();
        var access = Substitute.For<IObjectStorageAccess>();
        access.Storage.Returns(storage);
        host.TryGet<IObjectStorageAccess>().Returns(access);
        return storage;
    }
}
