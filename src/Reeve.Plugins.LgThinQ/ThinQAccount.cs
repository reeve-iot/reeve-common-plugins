using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Reeve.Contracts;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.Plugins.LgThinQ.Api;
using Reeve.Plugins.LgThinQ.Devices;

namespace Reeve.Plugins.LgThinQ;

internal sealed partial class ThinQAccount(ThinQApi api, IDeviceEventSink events, Action onStateDue, TimeProvider clock, ILogger logger)
{
    private const int ListsBeforeRemoval = 2;

    private static readonly TimeSpan EnergyRetry = TimeSpan.FromHours(6);

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, ThinQAppliance> appliances = new(StringComparer.Ordinal);
    private volatile string note = string.Empty;

    public string Note => note;

    public TimeSpan CommandSpacing { get; init; } = TimeSpan.FromSeconds(2);

    public async Task SynchroniseAsync(bool rereadProfiles, CancellationToken ct)
    {
        var listed = await api.GetDevicesAsync(ct).ConfigureAwait(false);
        var supported = listed.Where(device => ThinQUnits.Supports(device.Type)).ToList();
        note = Describe(supported.Count, listed.Where(device => !ThinQUnits.Supports(device.Type)));

        foreach (var device in supported)
        {
            await SynchroniseAsync(device, rereadProfiles, ct).ConfigureAwait(false);
        }

        await RemoveMissingAsync(supported.Select(device => device.Id).ToHashSet(StringComparer.Ordinal), ct).ConfigureAwait(false);
    }

    public void RequestStates()
    {
        foreach (var appliance in Snapshot())
        {
            appliance.StateDue = true;
        }
    }

    public async Task ReadStatesAsync(CancellationToken ct)
    {
        foreach (var appliance in Snapshot().Where(appliance => appliance.StateDue))
        {
            await ExclusiveAsync(() => ReadStateAsync(appliance, ct), ct).ConfigureAwait(false);
        }
    }

    public async Task RenewSubscriptionsAsync(CancellationToken ct)
    {
        foreach (var appliance in Snapshot().Where(appliance => appliance.Subscribed))
        {
            await ForApplianceAsync(appliance, "renewing its event subscription", () => api.RenewEventsAsync(appliance.Listed.Id, ct))
                .ConfigureAwait(false);
        }
    }

    public async Task ReadEnergyAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var day = ThinQEnergy.LastFinishedDay(now);
        foreach (var appliance in Snapshot().Where(appliance =>
                     appliance.ReportsEnergy && now >= appliance.NextEnergyRead && (appliance.Energy?.Day != day || appliance.Energy.OnDay is null)))
        {
            await ForApplianceAsync(appliance, "reading its energy usage", async () =>
            {
                var id = appliance.Listed.Id;
                var energy = new ThinQEnergy(day,
                    await api.GetEnergyUsageAsync(id, monthly: false, day, ct).ConfigureAwait(false),
                    await api.GetEnergyUsageAsync(id, monthly: true, day, ct).ConfigureAwait(false),
                    await api.GetEnergyUsageAsync(id, monthly: true, day.AddMonths(-1), ct).ConfigureAwait(false));
                await ExclusiveAsync(() =>
                {
                    appliance.Energy = energy;
                    return PublishAsync(appliance, ct);
                }, ct).ConfigureAwait(false);
            }).ConfigureAwait(false);
            appliance.NextEnergyRead = now + EnergyRetry;
        }
    }

    public Task TakeMessageAsync(JsonObject message, CancellationToken ct)
    {
        var body = message.Child("event") ?? message.Child("push") ?? message;
        return body["deviceId"].Text() is { } id && Find(id) is { } appliance
            ? ExclusiveAsync(() => TakeMessageAsync(appliance, body, ct), ct)
            : Task.CompletedTask;
    }

    public async Task MarkUnavailableAsync(CancellationToken ct)
    {
        foreach (var appliance in Snapshot())
        {
            appliance.StateDue = true;
            await ExclusiveAsync(() => ReportOfflineAsync(appliance, ct), ct).ConfigureAwait(false);
        }
    }

    public Task ExecuteAsync(string sourceId, DeviceCommand command, CancellationToken ct) =>
        ExclusiveAsync(() => ExecuteExclusiveAsync(sourceId, command, ct), ct);

    private async Task SynchroniseAsync(ThinQListedDevice device, bool rereadProfile, CancellationToken ct)
    {
        var known = Find(device.Id);
        if (known is null || rereadProfile || known.Listed.Type != device.Type)
        {
            await ForApplianceAsync(device, "reading its profile", () => LoadAsync(device, known, ct)).ConfigureAwait(false);
        }
        else
        {
            await ExclusiveAsync(() =>
            {
                known.Rename(device);
                return Task.CompletedTask;
            }, ct).ConfigureAwait(false);
        }

        if (Find(device.Id) is not { } appliance)
        {
            return;
        }

        appliance.StateDue = true;
        appliance.TimesMissing = 0;
        if (!appliance.Subscribed)
        {
            await ForApplianceAsync(device, "subscribing to its events", async () =>
            {
                await api.SubscribeAsync(device.Id, ct).ConfigureAwait(false);
                appliance.Subscribed = true;
            }).ConfigureAwait(false);
        }
    }

    private async Task LoadAsync(ThinQListedDevice device, ThinQAppliance? known, CancellationToken ct)
    {
        var profile = await api.GetProfileAsync(device.Id, ct).ConfigureAwait(false);
        var reportsEnergy = false;
        await ForApplianceAsync(device, "reading its energy profile", async () =>
            reportsEnergy = await api.OffersEnergyUsageAsync(device.Id, ct).ConfigureAwait(false)).ConfigureAwait(false);

        var loaded = new ThinQAppliance(device, profile, reportsEnergy);
        if (loaded.Units.Count == 0)
        {
            LogNothingOffered(logger, device.Type, device.Model);
        }

        await ExclusiveAsync(() =>
        {
            loaded.State = known?.State;
            loaded.Energy = known?.Energy;
            loaded.Subscribed = known?.Subscribed ?? false;
            lock (appliances)
            {
                appliances[device.Id] = loaded;
            }

            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);
    }

    private async Task RemoveMissingAsync(HashSet<string> present, CancellationToken ct)
    {
        foreach (var gone in Snapshot().Where(appliance => !present.Contains(appliance.Listed.Id) && ++appliance.TimesMissing >= ListsBeforeRemoval))
        {
            lock (appliances)
            {
                appliances.Remove(gone.Listed.Id);
            }

            foreach (var unit in gone.Units)
            {
                await events.DeviceRemovedAsync(unit.SourceId, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task ReadStateAsync(ThinQAppliance appliance, CancellationToken ct)
    {
        try
        {
            appliance.State = await api.GetStateAsync(appliance.Listed.Id, ct).ConfigureAwait(false);
            appliance.StateDue = false;
            await PublishAsync(appliance, ct).ConfigureAwait(false);
        }
        catch (ThinQApiException ex) when (ex.Kind == ThinQErrorKind.DeviceOffline)
        {
            appliance.StateDue = false;
            appliance.State = null;
            await ReportOfflineAsync(appliance, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ConcernsOneAppliance(ex))
        {
            appliance.StateDue = false;
            LogApplianceFailed(logger, "reading its state", appliance.Listed.Type, ex.Message);
        }
    }

    private async Task ReportOfflineAsync(ThinQAppliance appliance, CancellationToken ct)
    {
        foreach (var unit in appliance.Units)
        {
            await AnnounceAsync(appliance, unit, appliance.State ?? new JsonObject(), ct).ConfigureAwait(false);
            await events.DeviceAvailabilityChangedAsync(unit.SourceId, false, ct).ConfigureAwait(false);
        }
    }

    private async Task TakeMessageAsync(ThinQAppliance appliance, JsonObject body, CancellationToken ct)
    {
        if (body["pushType"].Text() == "DEVICE_PUSH" && body["pushCode"].Text() is { } code && appliance.Units.Count > 0)
        {
            var now = clock.GetUtcNow();
            await events.DeviceEventOccurredAsync(
                appliance.Units[0].SourceId,
                new DeviceEventOccurredEvent(Guid.Empty, DeviceEventTypeTokens.Raw, new DeviceEventPayload(Raw: code), now),
                rawPayload: null, observedAtUtc: now, ct).ConfigureAwait(false);
        }
        else if (body["pushType"].Text() == "DEVICE_STATUS" && body["report"] is { } report)
        {
            if (appliance.State is not { } state)
            {
                appliance.StateDue = true;
                onStateDue();
                return;
            }

            appliance.State = ThinQJson.Merge(state, report);
            await PublishAsync(appliance, ct).ConfigureAwait(false);
        }
    }

    private async Task PublishAsync(ThinQAppliance appliance, CancellationToken ct)
    {
        if (appliance.State is not { } state)
        {
            return;
        }

        foreach (var unit in appliance.Units)
        {
            await AnnounceAsync(appliance, unit, state, ct).ConfigureAwait(false);
            if (unit.Read(state, appliance.Energy, clock.GetUtcNow()) is { } reading)
            {
                await events.DeviceStateChangedAsync(unit.SourceId, reading, rawVendorPayload: null, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task AnnounceAsync(ThinQAppliance appliance, ThinQUnit unit, JsonNode state, CancellationToken ct)
    {
        var signature = appliance.Signature(unit, state);
        if (appliance.Announced.GetValueOrDefault(unit.SourceId) != signature)
        {
            await events.DeviceDiscoveredAsync(unit.Describe(state), ct).ConfigureAwait(false);
            appliance.Announced[unit.SourceId] = signature;
        }
    }

    private async Task ExecuteExclusiveAsync(string sourceId, DeviceCommand command, CancellationToken ct)
    {
        var (appliance, unit) = Snapshot()
            .SelectMany(candidate => candidate.Units.Select(unit => (Appliance: candidate, Unit: unit)))
            .FirstOrDefault(entry => entry.Unit.SourceId == sourceId);
        if (unit is null || appliance.State is not { } state)
        {
            throw new InvalidOperationException("The appliance is offline or has not been read from LG yet, so the command was not sent.");
        }

        var requests = unit.Translate(command, state);
        if (requests.Count == 0)
        {
            throw new NotSupportedException($"The command for {unit.FriendlyName} carries no value.");
        }

        try
        {
            for (var done = 0; done < requests.Count; done++)
            {
                if (done > 0)
                {
                    await Task.Delay(CommandSpacing, clock, ct).ConfigureAwait(false);
                }

                await SendAsync(appliance, requests[done], done, requests.Count, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            await PublishAfterCommandAsync(appliance).ConfigureAwait(false);
        }
    }

    private async Task PublishAfterCommandAsync(ThinQAppliance appliance)
    {
        try
        {
            await PublishAsync(appliance, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Publishing the state after a command failed; the next update publishes it.");
        }
    }

    private async Task SendAsync(ThinQAppliance appliance, ThinQRequest request, int done, int total, CancellationToken ct)
    {
        try
        {
            await api.ControlAsync(appliance.Listed.Id, request.Payload, ct).ConfigureAwait(false);
        }
        catch (ThinQApiException ex) when (ex.Code == request.HarmlessError)
        {
            LogAlreadyThere(logger, appliance.Listed.Type, ex.Code);
        }
        catch (ThinQApiException ex) when (ex.Kind != ThinQErrorKind.Unconfirmed && done == 0)
        {
            throw new InvalidOperationException($"{ex.Message} The command was not carried out.", ex);
        }
        catch (ThinQApiException ex) when (ex.Kind != ThinQErrorKind.Unconfirmed)
        {
            throw new TimeoutException($"{ex.Message} {done} of {total} parts of the command were carried out before.", ex);
        }
        catch (Exception ex) when (ex is ThinQApiException or HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            throw new TimeoutException("LG did not confirm the command. It may have been carried out; check the appliance before you repeat it.", ex);
        }

        if (request.Expected is { } expected)
        {
            appliance.State = ThinQJson.Merge(appliance.State!, expected);
        }
    }

    private Task ForApplianceAsync(ThinQAppliance appliance, string what, Func<Task> action) => ForApplianceAsync(appliance.Listed, what, action);

    private async Task ForApplianceAsync(ThinQListedDevice device, string what, Func<Task> action)
    {
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception ex) when (ConcernsOneAppliance(ex))
        {
            LogApplianceFailed(logger, what, device.Type, ex.Message);
        }
    }

    private static bool ConcernsOneAppliance(Exception ex) =>
        ex is InvalidDataException || (ex is ThinQApiException { ConcernsWholeAccount: false } refused && refused.Code != "http");

    private ThinQAppliance? Find(string id)
    {
        lock (appliances)
        {
            return appliances.GetValueOrDefault(id);
        }
    }

    private List<ThinQAppliance> Snapshot()
    {
        lock (appliances)
        {
            return [.. appliances.Values];
        }
    }

    private async Task ExclusiveAsync(Func<Task> action, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await action().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private static string Describe(int supported, IEnumerable<ThinQListedDevice> unsupported)
    {
        var types = string.Join(", ", unsupported.Select(device => device.Type).Distinct().Order(StringComparer.Ordinal));
        var count = supported == 0 ? "The account has no appliance this plugin supports." : $"{supported} appliance(s).";
        return types.Length == 0 ? count : $"{count} Not supported: {types}.";
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "LG ThinQ: {What} failed for an appliance of type {Type}: {Reason}")]
    private static partial void LogApplianceFailed(ILogger logger, string what, string type, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "LG ThinQ: the profile of a {Type} ({Model}) offers nothing this plugin supports.")]
    private static partial void LogNothingOffered(ILogger logger, string type, string? model);

    [LoggerMessage(Level = LogLevel.Debug, Message = "LG ThinQ: a {Type} was already in the requested state (LG error {Code}).")]
    private static partial void LogAlreadyThere(ILogger logger, string type, string code);
}
