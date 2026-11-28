namespace Reeve.Plugins.Nut.Protocol;

internal interface INutConnection : IAsyncDisposable
{
    Task<IReadOnlyList<string>> ListUpsAsync(CancellationToken ct);

    Task<IReadOnlyDictionary<string, string>> ListVarsAsync(string upsName, CancellationToken ct);
}
