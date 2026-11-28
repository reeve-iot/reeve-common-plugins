using Reeve.PluginAbstractions;

namespace Reeve.Plugins.Notifications.Tests;

internal sealed class TestHttpEgress(IHttpClientFactory factory) : IHttpEgress
{
    public HttpClient CreateHttpClient(PluginHttpClientOptions? options = null)
        => factory.CreateClient(string.Empty);
}
