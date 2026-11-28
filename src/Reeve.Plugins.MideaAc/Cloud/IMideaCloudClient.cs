namespace Reeve.Plugins.MideaAc.Cloud;

internal interface IMideaCloudClient
{
    Task<IReadOnlyList<MideaCloudToken>> GetTokensAsync(ulong deviceId, CancellationToken cancellationToken);
}
