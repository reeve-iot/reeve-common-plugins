using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Reeve.Plugins.TpLink.Simulator;

internal sealed record HttpAsk(string Path, IReadOnlyDictionary<string, string> Query, string? Cookie, byte[] Body, object Connection);

internal sealed record HttpAnswer(int Status, byte[] Body, string? SetCookie = null, string ContentType = "application/octet-stream");

internal sealed class HttpServer : IDisposable
{
    private readonly TcpListener listener;
    private readonly Func<HttpAsk, HttpAnswer?> answer;
    private readonly CancellationTokenSource stop = new();
    private readonly CancellationToken stopped;

    public HttpServer(IPEndPoint endPoint, Func<HttpAsk, HttpAnswer?> answer)
    {
        this.answer = answer;
        stopped = stop.Token;
        listener = new TcpListener(endPoint);
        listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        listener.Start();
        _ = AcceptAsync();
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    private async Task AcceptAsync()
    {
        while (!stopped.IsCancellationRequested)
        {
            try
            {
                _ = ServeAsync(await listener.AcceptTcpClientAsync(stopped));
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return;
            }
        }
    }

    private async Task ServeAsync(TcpClient client)
    {
        using var owned = client;
        try
        {
            var stream = client.GetStream();
            while (await ReadAsync(stream) is { } ask)
            {
                if (answer(ask) is not { } reply)
                {
                    await Task.Delay(Timeout.Infinite, stopped);
                    return;
                }

                var head = new StringBuilder($"HTTP/1.1 {reply.Status} {(reply.Status == 200 ? "OK" : "Error")}\r\n")
                    .Append($"Content-Type: {reply.ContentType}\r\nContent-Length: {reply.Body.Length}\r\n");
                if (reply.SetCookie is { } cookie)
                {
                    head.Append($"Set-Cookie: {cookie}\r\n");
                }

                await stream.WriteAsync((byte[])[.. Encoding.ASCII.GetBytes(head.Append("\r\n").ToString()), .. reply.Body], stopped);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
        {
        }
    }

    private async Task<HttpAsk?> ReadAsync(NetworkStream stream)
    {
        var head = new List<byte>();
        var one = new byte[1];
        while (head.Count < 4 || !(head[^4] == '\r' && head[^3] == '\n' && head[^2] == '\r' && head[^1] == '\n'))
        {
            if (await stream.ReadAsync(one, stopped) == 0 || head.Count > 16_384)
            {
                return null;
            }

            head.Add(one[0]);
        }

        var lines = Encoding.ASCII.GetString([.. head]).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var headers = lines.Skip(1).Select(line => line.Split(':', 2)).Where(parts => parts.Length == 2)
            .GroupBy(parts => parts[0].Trim().ToLowerInvariant())
            .ToDictionary(group => group.Key, group => string.Join("; ", group.Select(parts => parts[1].Trim())));
        var body = new byte[headers.TryGetValue("content-length", out var length) ? int.Parse(length) : 0];
        await stream.ReadExactlyAsync(body, stopped);

        var target = lines[0].Split(' ')[1].Split('?', 2);
        var query = (target.Length == 2 ? target[1] : "").Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2)).ToDictionary(pair => pair[0], pair => pair.Length == 2 ? pair[1] : "");
        return new HttpAsk(target[0], query, headers.GetValueOrDefault("cookie"), body, stream);
    }

    public void Dispose()
    {
        stop.Cancel();
        listener.Stop();
        stop.Dispose();
    }
}
