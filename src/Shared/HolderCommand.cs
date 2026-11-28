using Reeve.PluginAbstractions.Cluster;

namespace Reeve.Plugins.Shared;

internal static class HolderCommand
{
    private const string TimeoutReasonCode = "timeout";

    public static async Task SendAsync(Func<CancellationToken, Task> sendToHolder, string connection, string command,
        CancellationToken cancellationToken)
    {
        try
        {
            await sendToHolder(cancellationToken).ConfigureAwait(false);
        }
        catch (PluginHolderUnavailableException ex)
        {
            throw new InvalidOperationException(
                $"This replica does not hold {connection} and no replica that holds it ran {command} ({ex.Reason}), " +
                "so the command was NOT executed. It is safe to send it again.", ex);
        }
        catch (PluginHolderCallUnconfirmedException ex)
        {
            throw new TimeoutException(
                $"The replica that holds {connection} did not confirm {command}. It may have been executed.", ex);
        }
        catch (PluginHolderCallFailedException ex) when (string.Equals(ex.ReasonCode, TimeoutReasonCode, StringComparison.Ordinal))
        {
            throw new TimeoutException(
                $"The replica that holds {connection} timed out running {command} ({ex.ReasonCode}). " +
                "It may have been executed.", ex);
        }
        catch (PluginHolderCallFailedException ex)
        {
            throw new InvalidOperationException(
                $"The replica that holds {connection} answered {command} with a failure ({ex.ReasonCode}); " +
                "its log has the reason.", ex);
        }
    }
}
