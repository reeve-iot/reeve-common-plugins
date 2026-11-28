namespace Reeve.Plugins.Notifications;

internal static class PushFanOut
{
    public static async Task AwaitDevicesAsync(string service, IReadOnlyList<Task> deliveries)
    {
        await Task.WhenAll(deliveries).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        var failed = deliveries.Where(d => !d.IsCompletedSuccessfully).ToList();
        if (failed.Count == 0)
            return;

        var errors = failed
            .SelectMany(d => d.Exception?.InnerExceptions ?? [new TimeoutException($"{service} did not answer in time.")])
            .ToList();
        var unregistered = errors.Count(e => e is PushDeviceUnregisteredException);
        if (unregistered == errors.Count)
        {
            if (failed.Count < deliveries.Count)
                return;
            throw new PushDeviceUnregisteredException($"{service} reports every device of the user as unregistered; they were removed.");
        }

        var real = errors.Where(e => e is not PushDeviceUnregisteredException).ToList();
        throw new InvalidOperationException(string.Join(" ", real.Select(e => e.Message).Distinct()), new AggregateException(real));
    }
}
