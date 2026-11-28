using System.Text.Json;
using System.Text.Json.Serialization;

namespace Reeve.Plugins.MideaAc.Tests;

internal static class GoldenVectors
{
    private static readonly Lazy<Dictionary<string, IReadOnlyList<Vector>>> Loaded = new(Load);

    public static IReadOnlyList<Vector> PlaintextFrames => Loaded.Value["plaintext_frame"];

    public static IReadOnlyList<Vector> Packets => Loaded.Value["packet_5a5a"];

    public static IReadOnlyList<Vector> Envelopes => Loaded.Value["envelope_8370"];

    public static IReadOnlyList<Vector> StatePayloads => Loaded.Value["state_payload"];

    public static IReadOnlyList<Vector> DiscoveryProbe => Loaded.Value["discovery_probe"];

    public static IReadOnlyList<Vector> DiscoveryReply => Loaded.Value["discovery_reply"];

    public static IEnumerable<object[]> PlaintextFrameHexes =>
        PlaintextFrames.Select(v => new object[] { v.Hex });

    public static IEnumerable<object[]> PacketHexes =>
        Packets.Select(v => new object[] { v.Hex });

    public static IEnumerable<object[]> EnvelopeHexes =>
        Envelopes.Select(v => new object[] { v.Hex });

    private static Dictionary<string, IReadOnlyList<Vector>> Load()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "golden-vectors.json");
        if (!File.Exists(path))
        {
            throw new FileNotFoundException(
                $"Golden vectors not found at '{path}'. Without them the protocol tests would only be " +
                "checking the implementation against itself — that is not a suitable fallback, so this fails.",
                path);
        }

        var parsed = JsonSerializer.Deserialize<Dictionary<string, List<Vector>>>(File.ReadAllText(path))
            ?? throw new InvalidDataException($"'{path}' did not deserialise to a vector map.");

        return parsed.ToDictionary(kv => kv.Key, kv => (IReadOnlyList<Vector>)kv.Value);
    }

    internal sealed record Vector(
        [property: JsonPropertyName("source")] string Source,
        [property: JsonPropertyName("layer")] string Layer,
        [property: JsonPropertyName("kind")] string Kind,
        [property: JsonPropertyName("len")] int Len,
        [property: JsonPropertyName("hex")] string Hex,
        [property: JsonPropertyName("decoded")] Dictionary<string, JsonElement>? Decoded = null)
    {
        public byte[] Bytes => Convert.FromHexString(Hex);
    }
}
