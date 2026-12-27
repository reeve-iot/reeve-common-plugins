using System.Security.Cryptography;
using System.Text;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.Meross.Protocol;

namespace Reeve.Plugins.Meross.Devices;

internal abstract class MerossUnit(string sourceId, string friendlyName)
{
    public string SourceId { get; } = sourceId;

    public string FriendlyName { get; } = friendlyName;

    protected Guid Id { get; } = new(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId)).AsSpan(0, 16));

    public abstract string Signature { get; }

    public abstract TypedDiscoveredDevice Describe();

    public abstract CanonicalDevice? Read(MerossSnapshot snapshot, DateTimeOffset observedAt);

    public virtual bool IsReachable(MerossSnapshot snapshot) => true;

    public virtual IReadOnlyList<MerossRequest> Translate(DeviceCommand command, MerossSnapshot snapshot) =>
        throw new NotSupportedException($"{FriendlyName} is read-only and accepts no command.");

    protected NotSupportedException Unsupported(DeviceCommandValue value) =>
        new($"{FriendlyName} does not accept the capability {value.Key}.");

    protected InvalidOperationException NoReading() =>
        new($"{FriendlyName} has not reported its state yet, so the command was not sent.");
}
