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
    private const string ReadingProfile = "reading its profile";
    private const string ReadingState = "reading its state";
    private const string Subscribing = "subscribing to its events";

    private static readonly TimeSpan EnergyRetry = TimeSpan.FromHours(6);
    private static readonly TimeSpan RenewalInterval = TimeSpan.FromHours(ThinQAppliance.SubscriptionHours / 2.0);
    private static readonly TimeSpan RenewalRetry = TimeSpan.FromHours(1);
    private static readonly TimeSpan ReadSpacing = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, ThinQAppliance> appliances = new(StringComparer.Ordinal);
    private readonly ThinQTroubles troubles = new();
    private volatile string note = string.Empty;
    private volatile string? problem;

    public string Note => note;

    public string? Problem => problem;

    public TimeSpan CommandSpacing { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan ConfirmationDelay { get; init; } = TimeSpan.FromSeconds(10);

    public async Task SynchroniseAsync(bool rereadProfiles, CancellationToken ct)
    {
        var listed = await api.GetDevicesAsync(ct).ConfigureAwait(false);
        var supported = listed.Where(device => ThinQUnits.Supports(device.Type)).ToList();
        foreach (var device in supported)
        {
            await PrepareAsync(device, rereadProfiles, ct).ConfigureAwait(false);
            if (Find(device.Id) is { } appliance)
            {
                appliance.ReadBefore(clock.GetUtcNow());
                appliance.TimesMissing = 0;
            }
        }

        var present = supported.Select(device => device.Id).ToHashSet(StringComparer.Ordinal);
        await RemoveMissingAsync(present, ct).ConfigureAwait(false);
        troubles.KeepOnly(present);
        note = Describe(supported.Count, listed.Where(device => !ThinQUnits.Supports(device.Type)));
    }

    public async Task RetryAsync(CancellationToken ct)
    {
        foreach (var device in troubles.Due(clock.GetUtcNow(), ReadingProfile, Subscribing))
        {
            await PrepareAsync(device, rereadProfile: false, ct).ConfigureAwait(false);
        }
    }

    public void ReviewTroubles() => problem = troubles.Describe();

    public void RequestStates()
    {
        foreach (var appliance in Snapshot())
        {
            appliance.ReadBefore(clock.GetUtcNow());
        }
    }

    public TimeSpan TimeToNextRead(DateTimeOffset now, TimeSpan longest)
    {
        if (Snapshot().Min(appliance => appliance.ReadAt) is not { } next || next - now >= longest)
        {
            return longest;
        }

        return next > now ? next - now : TimeSpan.Zero;
    }

    public async Task ReadStatesAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var appliance in Snapshot().Where(appliance => appliance.ReadAt <= now))
        {
            await ExclusiveAsync(() => ReadDueStateAsync(appliance, ct), ct).ConfigureAwait(false);
        }
    }

    public async Task RenewSubscriptionsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var appliance in Snapshot().Where(appliance => appliance.RenewAt <= now))
        {
            var failed = await ForApplianceAsync(
                appliance.Listed, "renewing its event subscription", () => api.RenewEventsAsync(appliance.Listed.Id, ct), ct).ConfigureAwait(false);
            appliance.RenewAt = now + (failed is null ? RenewalInterval : RenewalRetry);
        }
    }

    public async Task ReadEnergyAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var day = ThinQEnergy.LastFinishedDay(now);
        foreach (var appliance in Snapshot().Where(appliance =>
                     appliance.ReportsEnergy && now >= appliance.NextEnergyRead && (appliance.Energy?.Day != day || appliance.Energy.OnDay is null)))
        {
            await ForApplianceAsync(appliance.Listed, "reading its energy usage", async () =>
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
            }, ct).ConfigureAwait(false);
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
            appliance.ReadBefore(clock.GetUtcNow());
            await ExclusiveAsync(() => ReportOfflineAsync(appliance, ct), ct).ConfigureAwait(false);
        }
    }

    public Task ExecuteAsync(string sourceId, DeviceCommand command, CancellationToken ct) =>
        ExclusiveAsync(() => ExecuteExclusiveAsync(sourceId, command, ct), ct);

    private async Task PrepareAsync(ThinQListedDevice device, bool rereadProfile, CancellationToken ct)
    {
        var known = Find(device.Id);
        if (known is null || rereadProfile || known.Listed.Type != device.Type || troubles.Has(device.Id, ReadingProfile))
        {
            await TryAsync(device, ReadingProfile, () => LoadAsync(device, known, ct), rereadProfile, ct).ConfigureAwait(false);
        }
        else
        {
            await ExclusiveAsync(() =>
            {
                known.Rename(device);
                return Task.CompletedTask;
            }, ct).ConfigureAwait(false);
        }

        if (Find(device.Id) is { RenewAt: null } appliance)
        {
            await TryAsync(device, Subscribing, async () =>
            {
                await api.SubscribeAsync(device.Id, ct).ConfigureAwait(false);
                appliance.RenewAt = clock.GetUtcNow() + RenewalInterval;
            }, rereadProfile, ct).ConfigureAwait(false);
        }
    }

    private async Task TryAsync(ThinQListedDevice device, string what, Func<Task> action, bool atOnce, CancellationToken ct)
    {
        if (!atOnce && troubles.IsWaiting(device.Id, what, clock.GetUtcNow()))
        {
            return;
        }

        if (await ForApplianceAsync(device, what, action, ct).ConfigureAwait(false) is { } reason)
        {
            troubles.Failed(device, what, reason, clock.GetUtcNow());
        }
        else
        {
            troubles.Succeeded(device.Id, what);
        }
    }

    private async Task LoadAsync(ThinQListedDevice device, ThinQAppliance? known, CancellationToken ct)
    {
        var profile = await api.GetProfileAsync(device.Id, ct).ConfigureAwait(false);
        var reportsEnergy = false;
        await ForApplianceAsync(device, "reading its energy profile", async () =>
            reportsEnergy = await api.OffersEnergyUsageAsync(device.Id, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

        var loaded = new ThinQAppliance(device, profile, reportsEnergy);
        if (loaded.Units.Count == 0)
        {
            LogNothingOffered(logger, device.Type, device.Model);
        }

        await ExclusiveAsync(() =>
        {
            if (known is not null)
            {
                loaded.Inherit(known);
            }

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

    private async Task ReadDueStateAsync(ThinQAppliance appliance, CancellationToken ct)
    {
        if (appliance.ReadAt is not { } due || due > clock.GetUtcNow())
        {
            return;
        }

        var device = appliance.Listed;
        var reason = await ForApplianceAsync(device, ReadingState, () => ReadStateAsync(appliance, ct), ct).ConfigureAwait(false);
        appliance.FinishReading();
        if (reason is null)
        {
            troubles.Succeeded(device.Id, ReadingState);
        }
        else
        {
            appliance.ReadBefore(troubles.Failed(device, ReadingState, reason, clock.GetUtcNow()));
        }
    }

    private async Task ReadStateAsync(ThinQAppliance appliance, CancellationToken ct)
    {
        appliance.LastRead = clock.GetUtcNow();
        try
        {
            appliance.TakeState(await api.GetStateAsync(appliance.Listed.Id, ct).ConfigureAwait(false));
        }
        catch (ThinQApiException ex) when (ex.Kind == ThinQErrorKind.DeviceOffline)
        {
            await ReportOfflineAsync(appliance, ct).ConfigureAwait(false);
            return;
        }

        await PublishAsync(appliance, ct).ConfigureAwait(false);
    }

    private async Task ReportOfflineAsync(ThinQAppliance appliance, CancellationToken ct)
    {
        appliance.Offline = true;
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
            if (appliance.State is null || appliance.Offline)
            {
                appliance.ReadBefore(Later(clock.GetUtcNow(), appliance.LastRead + ReadSpacing));
                onStateDue();
                return;
            }

            appliance.TakeReport(report);
            await PublishAsync(appliance, ct).ConfigureAwait(false);
        }
    }

    private async Task PublishAsync(ThinQAppliance appliance, CancellationToken ct)
    {
        if (appliance.State is not { } state || appliance.Offline)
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

    private (ThinQAppliance Appliance, IReadOnlyList<ThinQRequest> Requests) Translate(string sourceId, DeviceCommand command)
    {
        var (appliance, unit) = Snapshot()
            .SelectMany(candidate => candidate.Units.Select(unit => (Appliance: candidate, Unit: unit)))
            .FirstOrDefault(entry => entry.Unit.SourceId == sourceId);
        if (unit is null || appliance.StateAsRequested is not { } state)
        {
            throw new InvalidOperationException("The appliance is offline or has not been read from LG yet, so the command was not sent.");
        }

        var requests = unit.Translate(command, state);
        if (requests.Count == 0)
        {
            throw new NotSupportedException($"The command for {unit.FriendlyName} carries no value.");
        }

        return (appliance, requests);
    }

    private async Task ExecuteExclusiveAsync(string sourceId, DeviceCommand command, CancellationToken ct)
    {
        var (appliance, requests) = Translate(sourceId, command);
        var confirmed = 0;
        try
        {
            for (var next = 0; next < requests.Count; next++)
            {
                if (next > 0)
                {
                    await Task.Delay(CommandSpacing, clock, ct).ConfigureAwait(false);
                }

                confirmed += await SendAsync(appliance, requests[next], isLast: next == requests.Count - 1, ct).ConfigureAwait(false) ? 1 : 0;
            }
        }
        catch (ThinQApiException ex)
        {
            if (ex.Kind == ThinQErrorKind.DeviceOffline)
            {
                await ReportOfflineAsync(appliance, ct).ConfigureAwait(false);
            }

            throw Failure(ex, confirmed, requests.Count);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            throw new TimeoutException("LG did not confirm the command. It may have been carried out; check the appliance before you repeat it.", ex);
        }
        finally
        {
            if (!appliance.Offline || confirmed > 0)
            {
                appliance.ConfirmAt(clock.GetUtcNow() + ConfirmationDelay, confirmed == requests.Count && requests.All(request => request.Requested is not null));
            }
        }
    }

    private static Exception Failure(ThinQApiException ex, int confirmed, int total)
    {
        var refused = ex.Kind is ThinQErrorKind.CommandRefused or ThinQErrorKind.DeviceOffline || ex.ConcernsWholeAccount;
        return (refused, confirmed) switch
        {
            (true, 0) => new InvalidOperationException($"{ex.Message} The command was not carried out.", ex),
            (true, _) => new TimeoutException($"{ex.Message} LG accepted {confirmed} of {total} parts of the command before.", ex),
            _ => new TimeoutException($"{ex.Message} It is not known whether the command was carried out; check the appliance before you repeat it.", ex),
        };
    }

    private async Task<bool> SendAsync(ThinQAppliance appliance, ThinQRequest request, bool isLast, CancellationToken ct)
    {
        try
        {
            await api.ControlAsync(appliance.Listed.Id, request.Payload, ct).ConfigureAwait(false);
        }
        catch (ThinQApiException ex) when (ex.Code == request.MeansDone)
        {
            return true;
        }
        catch (ThinQApiException ex) when (ex.Code == request.MeansUnclear && !isLast)
        {
            LogUnclear(logger, appliance.Listed.Type, ex.Code);
            return false;
        }
        catch (ThinQApiException ex) when (ex.Code == request.MeansUnclear)
        {
            throw new ThinQApiException(ex.Code, ex.Message, ThinQErrorKind.Unconfirmed);
        }

        if (request.Requested is { } settings)
        {
            appliance.Remember(settings);
        }

        return true;
    }

    private async Task<string?> ForApplianceAsync(ThinQListedDevice device, string what, Func<Task> action, CancellationToken ct)
    {
        try
        {
            await action().ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ConcernsOneAppliance(ex))
        {
            var reason = ex is OperationCanceledException ? "LG did not answer in time." : ex.Message;
            LogApplianceFailed(logger, what, device.Type, reason);
            return reason;
        }
    }

    private static bool ConcernsOneAppliance(Exception ex) =>
        ex is InvalidDataException or OperationCanceledException or ThinQApiException { ConcernsWholeAccount: false };

    private static DateTimeOffset Later(DateTimeOffset one, DateTimeOffset other) => one > other ? one : other;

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

    [LoggerMessage(Level = LogLevel.Debug, Message = "LG ThinQ: a {Type} answered the power command with {Code}; going on with the rest of the command.")]
    private static partial void LogUnclear(ILogger logger, string type, string code);
}
