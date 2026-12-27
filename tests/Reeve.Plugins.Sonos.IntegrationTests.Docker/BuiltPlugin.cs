using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Sonos.IntegrationTests;

internal static class BuiltPlugin
{
    public static string Path
    {
        get
        {
            var output = new DirectoryInfo(AppContext.BaseDirectory.TrimEnd(System.IO.Path.DirectorySeparatorChar));
            var configuration = output.Parent!.Name;
            var repository = output.Parent.Parent!.Parent!.Parent!.Parent!.FullName;
            return System.IO.Path.Combine(
                repository, "src", "Reeve.Plugins.Sonos", "bin", configuration, output.Name, "Reeve.Plugins.Sonos.dll");
        }
    }
}

internal sealed class UnguardedEgress : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) =>
        new() { Timeout = options?.Timeout ?? TimeSpan.FromSeconds(10) };
}
