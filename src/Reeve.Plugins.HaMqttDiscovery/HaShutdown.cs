using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.HaMqttDiscovery;

internal static class HaShutdown
{
    public static async Task AwaitAsync(Task task, string taskName, ILogger logger, Guid instanceId)
    {
        try { await task; }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "[HaDiscovery:{Id}] {TaskName} failed while stopping.", instanceId, taskName);
        }
    }
}
