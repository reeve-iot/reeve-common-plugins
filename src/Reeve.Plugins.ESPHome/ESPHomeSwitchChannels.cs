using Google.Protobuf;
using Reeve.Contracts.Devices.Canonical;

namespace Reeve.Plugins.ESPHome;

internal sealed class SwitchChannels
{
    private const string TypePath = "switch";
    private const string Member = "isOn";

    public static readonly SwitchChannels None = new([], new Dictionary<string, int>());

    private readonly Dictionary<uint, int> numberByKey = [];
    private readonly Dictionary<int, ListEntitiesSwitchResponse> entityByNumber = [];

    public SwitchChannels(IEnumerable<IMessage> entities, IReadOnlyDictionary<string, int> numbers)
    {
        foreach (var entity in entities.OfType<ListEntitiesSwitchResponse>())
        {
            if (!numbers.TryGetValue(entity.ObjectId, out var number)) continue;
            numberByKey[entity.Key] = number;
            entityByNumber[number] = entity;
        }
    }

    public static string KeyOf(int number) => CanonicalPropertyKey.Format(TypePath, number, Member);

    public static bool TryParseKey(string key, out int number)
    {
        number = 0;
        return CanonicalPropertyKey.TryParse(key, out var path, out number, out var member) && path == TypePath && member == Member;
    }

    public int Count => numberByKey.Count;

    public bool TryGetNumber(uint entityKey, out int number) => numberByKey.TryGetValue(entityKey, out number);

    public bool TryGetEntity(int number, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ListEntitiesSwitchResponse? entity) =>
        entityByNumber.TryGetValue(number, out entity);

    public Dictionary<string, object?> StatePayload(IReadOnlyDictionary<uint, IMessage> states)
    {
        var payload = new Dictionary<string, object?>(numberByKey.Count, StringComparer.Ordinal);
        foreach (var (entityKey, number) in numberByKey)
        {
            if (states.TryGetValue(entityKey, out var state) && state is SwitchStateResponse switchState)
            {
                payload[KeyOf(number)] = switchState.State;
            }
        }
        return payload;
    }

    public IReadOnlyList<SwitchCommandRequest> Translate(DeviceCommand command)
    {
        var requests = new List<SwitchCommandRequest>(command.Values.Count);
        var seen = new HashSet<int>();
        foreach (var value in command.Values)
        {
            if (value.Kind != CapabilityKind.Toggle || value.BoolValue is not { } on || !TryParseKey(value.Key, out var number))
            {
                throw new InvalidOperationException($"A switch device does not accept '{value.Key}'.");
            }
            if (!TryGetEntity(number, out var entity))
            {
                throw new InvalidOperationException($"The ESPHome node has no switch channel {number}.");
            }
            if (!seen.Add(number))
            {
                throw new InvalidOperationException($"The command sets switch channel {number} more than once.");
            }
            requests.Add(new SwitchCommandRequest { Key = entity.Key, State = on });
        }
        if (requests.Count == 0)
        {
            throw new InvalidOperationException("The command carries no switch channel value.");
        }
        return requests;
    }
}
