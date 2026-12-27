using System.Net.Sockets;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Reeve.Plugins.DenonAvr;

internal sealed partial class DenonAvrTelnetListener(
    string host, int port, Action stateChanged, ILogger logger, TimeProvider clock)
{
    private const int MaxLineLength = 512;

    private static readonly string[] StateEvents = ["PW", "ZM", "Z2", "Z3", "MV", "MU", "SI", "MS", "MN", "NS"];

    private volatile bool connected;
    private volatile TcpClient? connection;

    public TimeSpan ReconnectInterval { get; init; } = TimeSpan.FromSeconds(30);

    public bool Connected => connected;

    public static bool IsStateEvent(string line) =>
        !line.StartsWith("MVMAX", StringComparison.Ordinal)
        && StateEvents.Any(prefix => line.StartsWith(prefix, StringComparison.Ordinal));

    public void Reconnect() => connection?.Dispose();

    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ListenAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex) when (ex is SocketException or IOException or ObjectDisposedException)
            {
                LogDisconnected(logger, host, ex.Message);
            }
            finally
            {
                connection = null;
                connected = false;
            }

            try { await Task.Delay(ReconnectInterval, clock, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private async Task ListenAsync(CancellationToken ct)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(host, port, ct);
        connection = client;
        connected = true;
        LogConnected(logger, host);
        stateChanged();

        var stream = client.GetStream();
        var buffer = new byte[1024];
        var line = new StringBuilder();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, ct);
            if (read == 0) throw new IOException("The receiver closed the telnet connection.");
            foreach (var value in buffer.AsSpan(0, read))
                Accept((char)value, line);
        }
    }

    private void Accept(char value, StringBuilder line)
    {
        if (value != '\r')
        {
            if (line.Length < MaxLineLength) line.Append(value);
            return;
        }

        var text = line.ToString().Trim();
        line.Clear();
        if (IsStateEvent(text)) stateChanged();
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "[denonavr] telnet connected to {Host}; state changes are pushed.")]
    private static partial void LogConnected(ILogger logger, string host);

    [LoggerMessage(Level = LogLevel.Debug, Message = "[denonavr] telnet to {Host} is not connected ({Reason}); polling continues.")]
    private static partial void LogDisconnected(ILogger logger, string host, string reason);
}
