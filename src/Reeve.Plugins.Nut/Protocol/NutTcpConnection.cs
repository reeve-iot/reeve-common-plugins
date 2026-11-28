using System.Net.Sockets;
using System.Text;
using System.Text.Unicode;

namespace Reeve.Plugins.Nut.Protocol;

internal sealed class NutTcpConnection : INutConnection
{
    internal const int MaxLineBytes = 4096;
    internal const int MaxVariables = 1024;

    private readonly TcpClient client;
    private readonly NetworkStream stream;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly byte[] buffer = new byte[MaxLineBytes];
    private int bufferStart;
    private int bufferEnd;
    private bool broken;

    internal TimeSpan RequestTimeout { get; set; }

    private NutTcpConnection(TcpClient client, TimeSpan requestTimeout)
    {
        this.client = client;
        stream = client.GetStream();
        RequestTimeout = requestTimeout;
    }

    public static async Task<NutTcpConnection> ConnectAsync(string host, int port, TimeSpan requestTimeout, CancellationToken ct)
    {
        var endpoint = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        var client = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(requestTimeout);
            try
            {
                await client.ConnectAsync(host, port, timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Connecting to upsd at {endpoint} timed out.", e);
            }
            catch (SocketException e)
            {
                throw new IOException($"Cannot connect to upsd at {endpoint}: {e.Message}", e);
            }

            return new NutTcpConnection(client, requestTimeout);
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    public async Task<IReadOnlyList<string>> ListUpsAsync(CancellationToken ct)
    {
        var names = new List<string>();
        await RunAsync("LIST UPS", "LIST UPS", tokens =>
        {
            if (tokens.Count < 2 || tokens[0] != "UPS")
            {
                throw new NutProtocolException("Unexpected line in LIST UPS reply.");
            }

            if (names.Count >= MaxVariables)
            {
                throw new NutProtocolException("LIST UPS reply has too many entries.");
            }

            names.Add(tokens[1]);
        }, ct).ConfigureAwait(false);
        return names;
    }

    public async Task<IReadOnlyDictionary<string, string>> ListVarsAsync(string upsName, CancellationToken ct)
    {
        var vars = new Dictionary<string, string>(StringComparer.Ordinal);
        var count = 0;
        await RunAsync($"LIST VAR {upsName}", $"LIST VAR {upsName}", tokens =>
        {
            if (tokens.Count != 4 || tokens[0] != "VAR" || tokens[1] != upsName)
            {
                throw new NutProtocolException("Unexpected line in LIST VAR reply.");
            }

            if (++count > MaxVariables)
            {
                throw new NutProtocolException($"LIST VAR reply has more than {MaxVariables} variables.");
            }

            vars[tokens[2]] = tokens[3];
        }, ct).ConfigureAwait(false);
        return vars;
    }

    public ValueTask DisposeAsync()
    {
        broken = true;
        client.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task RunAsync(string request, string listName, Action<IReadOnlyList<string>> onItem, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(RequestTimeout);
        try
        {
            await gate.WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"'{request}' waited longer than {RequestTimeout} for an earlier request.", e);
        }

        try
        {
            if (broken)
            {
                throw new IOException("The upsd connection is no longer usable.");
            }

            try
            {
                await ExchangeAsync(request, listName, onItem, timeout.Token).ConfigureAwait(false);
            }
            catch (NutErrorException)
            {
                throw;
            }
            catch (Exception e)
            {
                broken = true;
                if (e is OperationCanceledException && !ct.IsCancellationRequested)
                {
                    throw new TimeoutException($"upsd did not answer '{request}' within {RequestTimeout}.", e);
                }

                if (e is ObjectDisposedException)
                {
                    throw new IOException("The upsd connection was closed during the request.", e);
                }

                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task ExchangeAsync(string request, string listName, Action<IReadOnlyList<string>> onItem, CancellationToken ct)
    {
        await stream.WriteAsync(Encoding.ASCII.GetBytes(request + "\n"), ct).ConfigureAwait(false);

        var first = NutLineTokenizer.Tokenize(await ReadLineAsync(ct).ConfigureAwait(false));
        if (first is ["ERR", var code, ..])
        {
            throw new NutErrorException(code);
        }

        if (!first.SequenceEqual(("BEGIN " + listName).Split(' ')))
        {
            throw new NutProtocolException($"Expected 'BEGIN {listName}' from upsd.");
        }

        var end = ("END " + listName).Split(' ');
        while (true)
        {
            var tokens = NutLineTokenizer.Tokenize(await ReadLineAsync(ct).ConfigureAwait(false));
            if (tokens.SequenceEqual(end))
            {
                return;
            }

            onItem(tokens);
        }
    }

    private async Task<string> ReadLineAsync(CancellationToken ct)
    {
        var line = new List<byte>();
        while (true)
        {
            if (bufferStart == bufferEnd)
            {
                bufferStart = 0;
                bufferEnd = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
                if (bufferEnd == 0)
                {
                    throw new IOException("upsd closed the connection before the reply was complete.");
                }
            }

            var b = buffer[bufferStart++];
            if (b == (byte)'\n')
            {
                if (line.Count > 0 && line[^1] == (byte)'\r')
                {
                    line.RemoveAt(line.Count - 1);
                }

                return Decode(line.ToArray());
            }

            if (line.Count >= MaxLineBytes)
            {
                throw new NutProtocolException($"upsd line exceeds {MaxLineBytes} bytes.");
            }

            line.Add(b);
        }
    }

    private static string Decode(byte[] line) =>
        Utf8.IsValid(line) ? Encoding.UTF8.GetString(line) : Encoding.Latin1.GetString(line);
}
