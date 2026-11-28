namespace Reeve.Plugins.ESPHome.Tests;

internal static class TestWaits
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(20);

    public static Task WaitUntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null) =>
        WaitUntilAsync(() => Task.FromResult(condition()), what, timeout);

    public static async Task WaitUntilAsync(Func<Task<bool>> condition, string what, TimeSpan? timeout = null)
    {
        var limit = timeout ?? DefaultTimeout;
        var deadline = DateTime.UtcNow + limit;
        while (true)
        {
            if (await condition())
            {
                return;
            }

            if (DateTime.UtcNow >= deadline)
            {
                throw new TimeoutException($"Timed out after {limit.TotalSeconds:0.#}s waiting for {what}.");
            }

            await Task.Delay(20);
        }
    }

    public static async Task WaitForSignalAsync(Task signal, string what, TimeSpan? timeout = null)
    {
        var limit = timeout ?? DefaultTimeout;
        try
        {
            await signal.WaitAsync(limit);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"Timed out after {limit.TotalSeconds:0.#}s waiting for {what}.");
        }
    }

    public static Task WaitForHandshakeAsync(MockESPHomeServer server, TimeSpan? timeout = null) =>
        WaitUntilAsync(
            () => server.ReceivedMessages.OfType<SubscribeStatesRequest>().Any(),
            "the ESPHome handshake to reach SubscribeStates",
            timeout);
}
