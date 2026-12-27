using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Canonical;

internal sealed class CommandTranslation(DeviceCommand command, string deviceName)
{
    private readonly DeviceCommandReader reader = new(command);
    private readonly HashSet<string> handled = new(StringComparer.Ordinal);
    private readonly List<HapWrite> writes = [];

    public DeviceCommandReader Reader => reader;

    public void Toggle(string key, HapCharacteristic? target)
    {
        if (reader.GetToggle(key) is { } value)
        {
            Add(key, target, value ? 1 : 0);
        }
    }

    public void Number(string key, HapCharacteristic? target, Func<double, double>? convert = null)
    {
        if (reader.GetNumber(key) is { } value)
        {
            Add(key, target, convert is null ? value : convert(value));
        }
    }

    public void Token(string key, HapCharacteristic? target, IReadOnlyDictionary<string, int> wireValues)
    {
        if (reader.GetToken(key) is not { } token)
        {
            return;
        }

        if (!wireValues.TryGetValue(token, out var wire) || target is null || !target.Allows(wire))
        {
            throw new NotSupportedException($"{deviceName} cannot be set to '{token}' for {key}.");
        }

        Add(key, target, wire);
    }

    public void Add(string key, HapCharacteristic? target, double value)
    {
        if (target is not { Writable: true })
        {
            throw new NotSupportedException($"{deviceName} does not accept commands for {key}.");
        }

        handled.Add(key);
        writes.RemoveAll(write => write.Id == target.Id);
        writes.Add(new HapWrite(target.Id, target.ToWire(value)));
    }

    public IReadOnlyList<HapWrite> Complete()
    {
        var unknown = command.Values.Select(value => value.Key).Where(key => !handled.Contains(key)).Distinct().ToList();
        if (unknown.Count > 0)
        {
            throw new NotSupportedException($"{deviceName} does not support the capability: {string.Join(", ", unknown)}.");
        }

        return writes;
    }
}
