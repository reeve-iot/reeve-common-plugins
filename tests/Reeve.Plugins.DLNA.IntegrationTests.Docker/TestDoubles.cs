using Reeve.PluginAbstractions;

namespace Reeve.Plugins.DLNA.IntegrationTests;

internal sealed class FakeHttpEgress : IHttpEgress
{
    public System.Net.Http.HttpClient CreateHttpClient(PluginHttpClientOptions? options = null) => new();
}
