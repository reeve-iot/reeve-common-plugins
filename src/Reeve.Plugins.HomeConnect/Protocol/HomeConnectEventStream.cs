using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Reeve.Plugins.HomeConnect.Protocol;

internal enum StreamEventKind
{
    Status,
    Notify,
    Event,
    Connected,
    Disconnected,
    Paired,
    Depaired,
}

internal sealed record StreamEvent(StreamEventKind Kind, string ApplianceId, IReadOnlyList<JsonElement> Items);

internal static class HomeConnectEventStream
{
    internal static readonly TimeSpan SilenceLimit = TimeSpan.FromSeconds(120);

    private const int LongestEvent = 1024 * 1024;

    public static async IAsyncEnumerable<StreamEvent> ReadAsync(
        Stream stream, TimeProvider clock, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        using var silence = new CancellationTokenSource(SilenceLimit, clock);
        using var either = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, silence.Token);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        var buffer = new char[4096];
        var assembler = new Assembler();
        while (true)
        {
            int read;
            try
            {
                read = await reader.ReadAsync(buffer.AsMemory(), either.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (silence.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
            {
                throw new HomeConnectException(
                    HomeConnectFailure.Unreachable, "The Home Connect event stream went silent.", inner: ex);
            }
            catch (Exception ex) when (HomeConnectJson.IsTransportFailure(ex, cancellationToken))
            {
                throw new HomeConnectException(
                    HomeConnectFailure.Unreachable, "The Home Connect event stream was cut off.", inner: ex);
            }

            if (read == 0)
            {
                throw new HomeConnectException(HomeConnectFailure.Unreachable, "Home Connect ended the event stream.");
            }

            silence.CancelAfter(SilenceLimit);
            foreach (var received in assembler.Take(buffer.AsMemory(0, read)))
            {
                yield return received;
            }
        }
    }

    private sealed class Assembler
    {
        private readonly StringBuilder _line = new();
        private readonly StringBuilder _data = new();
        private string _event = "";
        private string _id = "";
        private bool _afterReturn;

        public IEnumerable<StreamEvent> Take(ReadOnlyMemory<char> chunk)
        {
            for (var index = 0; index < chunk.Length; index++)
            {
                var character = chunk.Span[index];
                if (character == '\n' && _afterReturn)
                {
                    _afterReturn = false;
                    continue;
                }

                _afterReturn = character == '\r';
                if (character is not ('\n' or '\r'))
                {
                    Append(character);
                    continue;
                }

                var line = _line.ToString();
                _line.Clear();
                if (EndLine(line) is { } complete)
                {
                    yield return complete;
                }
            }
        }

        private void Append(char character)
        {
            if (_line.Length + _data.Length >= LongestEvent)
            {
                throw new HomeConnectException(HomeConnectFailure.Unreachable, "Home Connect sent an event that is too long.");
            }

            _line.Append(character);
        }

        private StreamEvent? EndLine(string line)
        {
            if (line.Length == 0)
            {
                return EndEvent();
            }

            var colon = line.IndexOf(':', StringComparison.Ordinal);
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? "" : line[(colon + 1)..];
            value = value.StartsWith(' ') ? value[1..] : value;
            switch (field)
            {
                case "event":
                    _event = value;
                    break;
                case "id":
                    _id = value;
                    break;
                case "data":
                    _data.Append(value).Append('\n');
                    break;
            }

            return null;
        }

        private StreamEvent? EndEvent()
        {
            var (name, id, data) = (_event, _id, _data.ToString());
            (_event, _id) = ("", "");
            _data.Clear();
            return KindOf(name) is { } kind && id.Length > 0 ? new StreamEvent(kind, id, Items(data)) : null;
        }

        private static IReadOnlyList<JsonElement> Items(string data)
        {
            var parsed = HomeConnectJson.TryParse(data);
            if (HomeConnectJson.Member(parsed, "items") is not null)
            {
                return HomeConnectJson.List(parsed, "items").ToList();
            }

            return HomeConnectJson.Member(parsed, "key") is null ? [] : [parsed];
        }

        private static StreamEventKind? KindOf(string name) => name switch
        {
            "STATUS" => StreamEventKind.Status,
            "NOTIFY" => StreamEventKind.Notify,
            "EVENT" => StreamEventKind.Event,
            "CONNECTED" => StreamEventKind.Connected,
            "DISCONNECTED" => StreamEventKind.Disconnected,
            "PAIRED" => StreamEventKind.Paired,
            "DEPAIRED" => StreamEventKind.Depaired,
            _ => null,
        };
    }
}
