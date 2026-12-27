using System.Text.Json;
using System.Threading.Channels;
using Reeve.Plugins.HomeKitController.Model;

namespace Reeve.Plugins.HomeKitController.Protocol;

internal sealed class HapConnector(TimeSpan timeout) : IHapConnector
{
    public async Task<HapPairing> PairAsync(
        HapEndpoint endpoint, string setupCode, string controllerPairingId, Func<HapPairing, Task> keepUnconfirmed, CancellationToken cancellationToken)
    {
        await using var connection = await HapConnection.OpenAsync(endpoint.Host, endpoint.Port, timeout, cancellationToken).ConfigureAwait(false);
        return await HapPairingProtocol.PairSetupAsync(connection, endpoint, setupCode, controllerPairingId, keepUnconfirmed, cancellationToken)
            .ConfigureAwait(false);
    }

    public async Task<IHapSession> ConnectAsync(HapEndpoint endpoint, HapPairing pairing, CancellationToken cancellationToken)
    {
        var connection = await HapConnection.OpenAsync(endpoint.Host, endpoint.Port, timeout, cancellationToken).ConfigureAwait(false);
        try
        {
            await HapPairingProtocol.PairVerifyAsync(connection, endpoint.Host, pairing, cancellationToken).ConfigureAwait(false);
            return new HapClient(connection);
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }
}

internal sealed class HapClient : IHapSession
{
    private const int IdsPerRequest = 64;

    private readonly HapConnection connection;
    private readonly Channel<IReadOnlyDictionary<HapCharacteristicId, HapValue>> events =
        Channel.CreateUnbounded<IReadOnlyDictionary<HapCharacteristicId, HapValue>>();
    private readonly Task pump;

    public HapClient(HapConnection connection)
    {
        this.connection = connection;
        pump = Task.Run(PumpEventsAsync);
    }

    public ChannelReader<IReadOnlyDictionary<HapCharacteristicId, HapValue>> Events => events.Reader;

    public async Task<IReadOnlyList<HapAccessory>> GetAccessoriesAsync(CancellationToken cancellationToken)
    {
        var response = await connection.SendAsync("GET", "/accessories", null, [], cancellationToken).ConfigureAwait(false);
        if (response.StatusCode != 200)
        {
            throw new HapProtocolException($"The accessory answered the attribute database request with HTTP {response.StatusCode}.");
        }

        return HapAccessoryDatabase.Parse(response.Body);
    }

    public async Task<HapReading> ReadAsync(
        IReadOnlyCollection<HapCharacteristicId> ids, CancellationToken cancellationToken)
    {
        var values = new Dictionary<HapCharacteristicId, HapValue>();
        var unreachable = new HashSet<HapCharacteristicId>();
        foreach (var batch in ids.Chunk(IdsPerRequest))
        {
            var target = "/characteristics?id=" + string.Join(',', batch.Select(id => id.ToString()));
            var response = await connection.SendAsync("GET", target, null, [], cancellationToken).ConfigureAwait(false);
            if (response.StatusCode is not (200 or 207))
            {
                throw new HapProtocolException($"The accessory answered a characteristic read with HTTP {response.StatusCode}.");
            }

            foreach (var (id, value, status) in ParseCharacteristics(response.Body))
            {
                if (status == 0 && value is { } read)
                {
                    values[id] = read;
                }
                else if (status == HapStatus.UnableToCommunicate)
                {
                    unreachable.Add(id);
                }
            }
        }

        return new HapReading(values, unreachable);
    }

    public async Task WriteAsync(IReadOnlyCollection<HapWrite> writes, CancellationToken cancellationToken)
    {
        var body = BuildBody(writer =>
        {
            foreach (var write in writes)
            {
                writer.WriteStartObject();
                writer.WriteNumber("aid", write.Id.Aid);
                writer.WriteNumber("iid", write.Id.Iid);
                writer.WritePropertyName("value");
                write.Value.WriteTo(writer);
                writer.WriteEndObject();
            }
        });

        IReadOnlyDictionary<HapCharacteristicId, int> refused;
        try
        {
            refused = await PutAsync(body, "write", cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or HapConnectionLostException)
        {
            throw new TimeoutException($"The accessory did not confirm the command: {ex.Message} It may have been executed.", ex);
        }

        if (refused.Count > 0)
        {
            var (id, status) = refused.First();
            throw new HapCharacteristicException(status,
                $"The accessory refused the write of characteristic {id}: {HapStatus.Describe(status)}.");
        }
    }

    public async Task<IReadOnlyDictionary<HapCharacteristicId, int>> SubscribeAsync(
        IReadOnlyCollection<HapCharacteristicId> ids, CancellationToken cancellationToken)
    {
        var refused = new Dictionary<HapCharacteristicId, int>();
        foreach (var batch in ids.Chunk(IdsPerRequest))
        {
            var body = BuildBody(writer =>
            {
                foreach (var id in batch)
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("aid", id.Aid);
                    writer.WriteNumber("iid", id.Iid);
                    writer.WriteBoolean("ev", true);
                    writer.WriteEndObject();
                }
            });

            foreach (var (id, status) in await PutAsync(body, "event subscription", cancellationToken).ConfigureAwait(false))
            {
                refused[id] = status;
            }
        }

        return refused;
    }

    public async Task RemovePairingAsync(string controllerPairingId, CancellationToken cancellationToken)
    {
        try
        {
            await HapPairingProtocol.RemovePairingAsync(connection, controllerPairingId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or HapConnectionLostException)
        {
            throw new HapRemovalUnconfirmedException(ex.Message, ex);
        }
    }

    private async Task<IReadOnlyDictionary<HapCharacteristicId, int>> PutAsync(byte[] body, string what, CancellationToken cancellationToken)
    {
        var response = await connection.SendAsync("PUT", "/characteristics", HapHttp.JsonContentType, body, cancellationToken)
            .ConfigureAwait(false);
        var refused = new Dictionary<HapCharacteristicId, int>();
        if (response.StatusCode == 204)
        {
            return refused;
        }

        if (response.StatusCode != 207)
        {
            throw new HapProtocolException($"The accessory answered a characteristic {what} with HTTP {response.StatusCode}.");
        }

        foreach (var (id, _, status) in ParseCharacteristics(response.Body))
        {
            if (status != 0)
            {
                refused[id] = status;
            }
        }

        return refused;
    }

    private static byte[] BuildBody(Action<Utf8JsonWriter> writeItems)
    {
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteStartArray("characteristics");
            writeItems(writer);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }

        return stream.ToArray();
    }

    private static List<(HapCharacteristicId Id, HapValue? Value, int Status)> ParseCharacteristics(byte[] body)
    {
        var result = new List<(HapCharacteristicId, HapValue?, int)>();
        try
        {
            using var document = JsonDocument.Parse(body);
            foreach (var item in document.RootElement.GetProperty("characteristics").EnumerateArray())
            {
                var id = new HapCharacteristicId(item.GetProperty("aid").GetInt64(), item.GetProperty("iid").GetInt64());
                var status = item.TryGetProperty("status", out var statusElement) && statusElement.TryGetInt32(out var code) ? code : 0;
                HapValue? value = item.TryGetProperty("value", out var valueElement) ? HapValue.FromJson(valueElement) : null;
                result.Add((id, value, status));
            }
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            throw new HapProtocolException("The accessory sent a characteristics message that could not be read.", ex);
        }

        return result;
    }

    private async Task PumpEventsAsync()
    {
        try
        {
            await foreach (var message in connection.Events.ReadAllAsync().ConfigureAwait(false))
            {
                var changes = new Dictionary<HapCharacteristicId, HapValue>();
                foreach (var (id, value, status) in ParseCharacteristics(message.Body))
                {
                    if (status == 0 && value is { } changed)
                    {
                        changes[id] = changed;
                    }
                }

                if (changes.Count > 0)
                {
                    events.Writer.TryWrite(changes);
                }
            }
        }
        catch (HapProtocolException ex)
        {
            events.Writer.TryComplete(ex);
        }
        finally
        {
            events.Writer.TryComplete();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await connection.DisposeAsync().ConfigureAwait(false);
        await pump.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}

internal static class HapStatus
{
    public const int UnableToCommunicate = -70402;

    public static string Describe(int status) => status switch
    {
        -70401 => "the request was denied for lack of privileges",
        UnableToCommunicate => "the accessory could not reach the device behind it",
        -70403 => "the resource is busy, try again",
        -70404 => "the characteristic is read-only",
        -70405 => "the characteristic is write-only",
        -70406 => "the characteristic does not support notifications",
        -70407 => "the accessory is out of resources",
        -70408 => "the operation timed out",
        -70409 => "the characteristic does not exist",
        -70410 => "the value is not valid for this characteristic",
        -70411 => "the write needs authorisation data the controller does not have",
        _ => $"status {status}",
    };
}
