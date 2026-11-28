using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Reeve.Plugins.Nut.Tests;

internal sealed class FakeUpsd : IAsyncDisposable
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource cts = new();
    private readonly List<TcpClient> clients = [];
    private readonly List<Task> handlers = [];
    private readonly ConcurrentQueue<Exception> faults = new();
    private readonly object gate = new();
    private readonly Task acceptLoop;
    private Dictionary<string, Dictionary<string, string>> upses;
    private string? nextVarError;
    private bool stale;
    private bool silent;
    private bool closeAfterRawReply;
    private Func<string, string?>? rawReply;
    private int connectionCount;
    private int disposed;

    public FakeUpsd(Dictionary<string, Dictionary<string, string>>? upses = null)
    {
        this.upses = upses ?? new();
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        Port = ((IPEndPoint)listener.LocalEndpoint).Port;
        acceptLoop = Task.Run(AcceptLoopAsync);
    }

    public int Port { get; }

    public IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> Upses
    {
        get
        {
            lock (gate)
            {
                return upses.ToDictionary(u => u.Key, u => (IReadOnlyDictionary<string, string>)new Dictionary<string, string>(u.Value));
            }
        }
    }

    public string? NextVarError
    {
        get { lock (gate) { return nextVarError; } }
        set { lock (gate) { nextVarError = value; } }
    }

    public bool Stale
    {
        get { lock (gate) { return stale; } }
        set { lock (gate) { stale = value; } }
    }

    public bool Silent
    {
        get { lock (gate) { return silent; } }
        set { lock (gate) { silent = value; } }
    }

    public bool CloseAfterRawReply
    {
        get { lock (gate) { return closeAfterRawReply; } }
        set { lock (gate) { closeAfterRawReply = value; } }
    }

    public Func<string, string?>? RawReply
    {
        get { lock (gate) { return rawReply; } }
        set { lock (gate) { rawReply = value; } }
    }

    public int ConnectionCount => Volatile.Read(ref connectionCount);

    public void Mutate(Action<Dictionary<string, Dictionary<string, string>>> change)
    {
        lock (gate)
        {
            change(upses);
        }
    }

    public Task DropClientsAsync()
    {
        TcpClient[] open;
        lock (gate)
        {
            open = clients.ToArray();
            clients.Clear();
        }

        foreach (var client in open)
        {
            try
            {
                client.LingerState = new LingerOption(true, 0);
            }
            catch (Exception)
            {
            }

            client.Dispose();
        }

        return Task.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref disposed, 1) == 1)
        {
            return;
        }

        cts.Cancel();
        listener.Stop();
        await DropClientsAsync();
        Task[] pending;
        lock (gate)
        {
            pending = handlers.ToArray();
        }

        await Task.WhenAll(pending.Append(acceptLoop).Select(RecordFailureAsync));
        cts.Dispose();
        if (!faults.IsEmpty)
        {
            throw new AggregateException("FakeUpsd handler faulted.", faults);
        }
    }

    private async Task RecordFailureAsync(Task task)
    {
        try
        {
            await task;
        }
        catch (Exception e)
        {
            faults.Enqueue(e);
        }
    }

    private bool IsExpected(Exception e) =>
        e is IOException or SocketException or ObjectDisposedException || (e is OperationCanceledException && cts.IsCancellationRequested);

    private async Task AcceptLoopAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(cts.Token);
            }
            catch (Exception e) when (IsExpected(e) && cts.IsCancellationRequested)
            {
                return;
            }

            Interlocked.Increment(ref connectionCount);
            lock (gate)
            {
                clients.Add(client);
                handlers.Add(Task.Run(() => HandleClientAsync(client)));
            }
        }
    }

    private async Task HandleClientAsync(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.ASCII);
            while (await reader.ReadLineAsync(cts.Token) is { } request)
            {
                var (reply, close) = Answer(request);
                if (reply is not null)
                {
                    await stream.WriteAsync(Encoding.Latin1.GetBytes(reply), cts.Token);
                }

                if (close)
                {
                    client.Dispose();
                    return;
                }
            }
        }
        catch (Exception e) when (IsExpected(e))
        {
        }
    }

    private (string? Reply, bool Close) Answer(string request)
    {
        lock (gate)
        {
            if (silent)
            {
                return (null, false);
            }

            if (rawReply?.Invoke(request) is { } raw)
            {
                return (raw, closeAfterRawReply);
            }

            if (request == "LIST UPS")
            {
                var sb = new StringBuilder("BEGIN LIST UPS\n");
                foreach (var name in upses.Keys)
                {
                    sb.Append($"UPS {name} \"{Escape(name)} description\"\n");
                }

                return (sb.Append("END LIST UPS\n").ToString(), false);
            }

            if (request.StartsWith("LIST VAR ", StringComparison.Ordinal))
            {
                return (ListVar(request["LIST VAR ".Length..]), false);
            }

            return ("ERR UNKNOWN-COMMAND\n", false);
        }
    }

    private string ListVar(string ups)
    {
        if (nextVarError is { } error)
        {
            nextVarError = null;
            return $"ERR {error}\n";
        }

        if (stale)
        {
            return "ERR DATA-STALE\n";
        }

        if (!upses.TryGetValue(ups, out var vars))
        {
            return "ERR UNKNOWN-UPS\n";
        }

        var sb = new StringBuilder($"BEGIN LIST VAR {ups}\n");
        foreach (var (name, value) in vars)
        {
            sb.Append($"VAR {ups} {name} \"{Escape(value)}\"\n");
        }

        return sb.Append($"END LIST VAR {ups}\n").ToString();
    }

    private static string Escape(string value) => value.Replace("\\", "\\\\").Replace("\"", "\\\"");
}
