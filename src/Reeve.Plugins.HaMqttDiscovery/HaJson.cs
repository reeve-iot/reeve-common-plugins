using System.Text.Json.Serialization;

namespace Reeve.Plugins.HaMqttDiscovery;

[JsonSerializable(typeof(Dictionary<string, Dictionary<string, int>>))]
[JsonSerializable(typeof(string))]
internal sealed partial class HaJson : JsonSerializerContext;
