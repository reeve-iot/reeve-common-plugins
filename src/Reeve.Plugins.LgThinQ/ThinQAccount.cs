using System.Collections.Concurrent;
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
    private const string Renewing = "renewing its event subscription";

    private static readonly TimeSpan EnergyRetry = TimeSpan.FromHours(6);
    private static readonly TimeSpan RenewalInterval = TimeSpan.FromHours(ThinQAppliance.SubscriptionHours / 2.0);
    private static readonly TimeSpan RenewalRetry = TimeSpan.FromHours(1);
    private static readonly TimeSpan ReadSpacing = TimeSpan.FromMinutes(1);

    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> commandOrder = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ThinQAppliance> appliances = new(StringComparer.Ordinal);
    private readonly ThinQTroubles troubles = new();
    private volatile string note = string.Empty;
    private volatile string? problem;

    public string Note => note;

    public string? Problem => problem;

    public long Readings { get; private set; }

    public TimeSpan CommandSpacing { get; init; } = TimeSpan.FromSeconds(2);

    public TimeSpan ConfirmationDelay { get; init; } = TimeSpan.FromSeconds(10);

    public Func<CancellationToken, Task> BetweenAppliances { get; init; } = _ => Task.CompletedTask;

    public async Task SynchroniseAsync(bool rereadProfiles, CancellationToken ct)
    {
        var listed = await api.GetDevicesAsync(ct).ConfigureAwait(false);
        var supported = listed.Where(device => ThinQUnits.Supports(device.Type)).ToList();
        foreach (var device in supported)
        {
            await BetweenAppliances(ct).ConfigureAwait(false);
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
            await BetweenAppliances(ct).ConfigureAwait(false);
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
            await BetweenAppliances(ct).ConfigureAwait(false);
            await ReadDueStateAsync(appliance, ct).ConfigureAwait(false);
        }
    }

    public async Task RenewSubscriptionsAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        foreach (var appliance in Snapshot().Where(appliance => appliance.RenewAt <= now))
        {
            await BetweenAppliances(ct).ConfigureAwait(false);
            await TryAsync(appliance.Listed, Renewing, () => api.RenewEventsAsync(appliance.Listed.Id, ct), true, ct).ConfigureAwait(false);
            appliance.RenewAt = now + (troubles.Has(appliance.Listed.Id, Renewing) ? RenewalRetry : RenewalInterval);
        }
    }

    public async Task ReadEnergyAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var day = ThinQEnergy.LastFinishedDay(now);
        foreach (var appliance in Snapshot().Where(appliance =>
                     appliance.ReportsEnergy && now >= appliance.NextEnergyRead && (appliance.Energy?.Day != day || appliance.Energy.OnDay is null)))
        {
            await BetweenAppliances(ct).ConfigureAwait(false);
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

    public async Task ExecuteAsync(string sourceId, DeviceCommand command, CancellationToken ct)
    {
        var order = commandOrder.GetOrAdd(FindUnit(sourceId).Appliance.Listed.Id, _ => new SemaphoreSlim(1, 1));
        await order.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await ExecuteInOrderAsync(sourceId, command, ct).ConfigureAwait(false);
        }
        finally
        {
            order.Release();
        }
    }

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

        await ExclusiveAsync(() =>
        {
            known?.Redescribe(device, profile, reportsEnergy);
            known ??= new ThinQAppliance(device, profile, reportsEnergy);
            lock (appliances)
            {
                appliances[device.Id] = known;
            }

            return Task.CompletedTask;
        }, ct).ConfigureAwait(false);
        if (known!.Units.Count == 0)
        {
            LogNothingOffered(logger, device.Type, device.Model);
        }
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
        if (!await ExclusiveAsync(() => Task.FromResult(appliance.TryBeginReading(clock.GetUtcNow())), ct).ConfigureAwait(false))
        {
            return;
        }

        Readings++;
        var device = appliance.Listed;
        appliance.LastRead = clock.GetUtcNow();
        JsonNode? state = null;
        var reason = await ForApplianceAsync(device, ReadingState, async () => state = await ReadStateAsync(device.Id, ct).ConfigureAwait(false), ct)
            .ConfigureAwait(false);
        await ExclusiveAsync(() => TakeReadingAsync(appliance, state, reason, ct), ct).ConfigureAwait(false);
    }

    private async Task<JsonNode?> ReadStateAsync(string id, CancellationToken ct)
    {
        try
        {
            return await api.GetStateAsync(id, ct).ConfigureAwait(false);
        }
        catch (ThinQApiException ex) when (ex.Kind == ThinQErrorKind.DeviceOffline)
        {
            return null;
        }
    }

    private async Task TakeReadingAsync(ThinQAppliance appliance, JsonNode? state, string? reason, CancellationToken ct)
    {
        var stillCurrent = appliance.TryFinishReading();
        if (reason is not null)
        {
            appliance.ReadBefore(troubles.Failed(appliance.Listed, ReadingState, reason, clock.GetUtcNow()));
            return;
        }

        troubles.Succeeded(appliance.Listed.Id, ReadingState);
        if (!stillCurrent)
        {
            return;
        }

        if (state is null)
        {
            await ReportOfflineAsync(appliance, ct).ConfigureAwait(false);
            return;
        }

        appliance.TakeState(state);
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
                appliance.KeepForReading(report);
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

    private (ThinQAppliance Appliance, ThinQUnit Unit) FindUnit(string sourceId) =>
        Snapshot()
            .SelectMany(appliance => appliance.Units.Where(unit => unit.SourceId == sourceId).Select(unit => (appliance, unit)))
            .Cast<(ThinQAppliance, ThinQUnit)?>().FirstOrDefault() ?? throw NotRead();

    private static InvalidOperationException NotRead() =>
        new("The appliance is offline or has not been read from LG yet, so the command was not sent.");

    private (ThinQAppliance Appliance, IReadOnlyList<ThinQRequest> Requests) BeginCommand(string sourceId, DeviceCommand command)
    {
        var (appliance, unit) = FindUnit(sourceId);
        var requests = unit.Translate(command, appliance.StateAsRequested ?? throw NotRead());
        if (requests.Count == 0)
        {
            throw new NotSupportedException($"The command for {unit.FriendlyName} carries no value.");
        }

        appliance.BeginCommand();
        return (appliance, requests);
    }

    private async Task ExecuteInOrderAsync(string sourceId, DeviceCommand command, CancellationToken ct)
    {
        var (appliance, requests) = await ExclusiveAsync(() => Task.FromResult(BeginCommand(sourceId, command)), ct).ConfigureAwait(false);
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
                await ExclusiveAsync(() => ReportOfflineAsync(appliance, ct), ct).ConfigureAwait(false);
            }

            throw Failure(ex, confirmed, requests.Count);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or InvalidDataException)
        {
            throw new TimeoutException("LG did not confirm the command. It may have been carried out; check the appliance before you repeat it.", ex);
        }
        finally
        {
            await ExclusiveAsync(() =>
            {
                EndCommand(appliance, requests, confirmed);
                return Task.CompletedTask;
            }, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private void EndCommand(ThinQAppliance appliance, IReadOnlyList<ThinQRequest> requests, int confirmed)
    {
        if (!appliance.Offline || confirmed > 0)
        {
            appliance.ConfirmAt(clock.GetUtcNow() + ConfirmationDelay, confirmed == requests.Count && requests.All(request => request.Requested is not null));
        }

        appliance.EndCommand();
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
            await ExclusiveAsync(() =>
            {
                appliance.Remember(settings);
                return Task.CompletedTask;
            }, ct).ConfigureAwait(false);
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

    private async Task ExclusiveAsync(Func<Task> action, CancellationToken ct) =>
        await ExclusiveAsync(async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);

    private async Task<T> ExclusiveAsync<T>(Func<Task<T>> action, CancellationToken ct)
    {
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await action().ConfigureAwait(false);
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
