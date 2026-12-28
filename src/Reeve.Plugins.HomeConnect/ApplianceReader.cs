using System.Collections.Immutable;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Reeve.Plugins.HomeConnect.Devices;
using Reeve.Plugins.HomeConnect.Protocol;

namespace Reeve.Plugins.HomeConnect;

internal abstract record ReadJob
{
    private volatile bool _obsolete;

    public bool IsObsolete => _obsolete;

    public void Drop() => _obsolete = true;
}

internal sealed record ListJob(bool ReadsEverything) : ReadJob;

internal sealed record ApplianceJob(string ApplianceId, ApplianceSnapshot? Known, DateTimeOffset QueuedAt) : ReadJob
{
    public IReadOnlySet<string>? Only { get; init; }

    public bool Wants(string part) => Only?.Contains(part) is not false;
}

internal sealed record OptionsJob(ApplianceSnapshot Known, string Program) : ReadJob;

internal abstract record ReadResult;

internal sealed record Listed(ListJob Job, IReadOnlyList<ApplianceInfo> Appliances, bool IsWhole, DateTimeOffset AskedAt) : ReadResult;

internal sealed record ListUnread : ReadResult;

internal sealed record ApplianceRead(ApplianceJob Job, ApplianceSnapshot Snapshot, DateTimeOffset StartedAt, DateTimeOffset ProgramsAt) : ReadResult;

internal sealed record ApplianceOffline(ApplianceJob Job) : ReadResult;

internal sealed record ApplianceUnread(ApplianceJob Job) : ReadResult;

internal sealed record ReadDeferred(ApplianceJob Job, DateTimeOffset Until) : ReadResult;

internal sealed record OptionsRead(OptionsJob Job, ImmutableDictionary<string, ApplianceItem> Options) : ReadResult;

internal sealed partial class ApplianceReader(HomeConnectClient api, RequestLogStore requests, TimeProvider clock, ILogger logger)
{
    private const string SettingsPart = "/settings";
    private const string StatusPart = "/status";
    private const string ProgramsPart = "/programs";
    private const string CommandsPart = "/commands";

    private readonly Channel<ReadJob> _jobs = Channel.CreateUnbounded<ReadJob>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Dictionary<(string Appliance, string Program), ImmutableDictionary<string, ApplianceItem>> _programOptions = [];

    public void Queue(ReadJob job) => _jobs.Writer.TryWrite(job);

    public async Task RunAsync(Func<ReadResult, ValueTask> deliver, CancellationToken live)
    {
        await foreach (var job in _jobs.Reader.ReadAllAsync(live).ConfigureAwait(false))
        {
            if (!job.IsObsolete && await DoAsync(job, live).ConfigureAwait(false) is { } result)
            {
                await deliver(result).ConfigureAwait(false);
            }

            await requests.SaveOftenAsync().ConfigureAwait(false);
        }
    }

    private async Task<ReadResult?> DoAsync(ReadJob job, CancellationToken live)
    {
        switch (job)
        {
            case ListJob list:
                return await ListAsync(list, live).ConfigureAwait(false);
            case ApplianceJob tooEarly when api.ReadsResumeAt(tooEarly.Only?.Count ?? 1) is { } until:
                return new ReadDeferred(tooEarly, until);
            case ApplianceJob appliance:
                return await ReadApplianceAsync(appliance, live).ConfigureAwait(false);
            case OptionsJob options:
                return await ReadOptionsAsync(options, live).ConfigureAwait(false);
            default:
                return null;
        }
    }

    private async Task<ReadResult> ListAsync(ListJob job, CancellationToken live)
    {
        try
        {
            var answer = await api.ReadAsync(HomeConnectRoute.Appliances, live).ConfigureAwait(false);
            if (HomeConnectJson.Member(answer, "homeappliances") is not { ValueKind: JsonValueKind.Array } list)
            {
                throw new HomeConnectException(
                    HomeConnectFailure.Unclear, "Home Connect answered without the list of appliances.");
            }

            var listed = list.EnumerateArray().Select(ApplianceInfo.Read).ToList();
            return new Listed(
                job, listed.OfType<ApplianceInfo>().ToList(), listed.Count > 0 && !listed.Contains(null), api.LastReadSentAt);
        }
        catch (HomeConnectException ex) when (!job.ReadsEverything && ConcernsOnlyTheRead(ex))
        {
            LogUnread(logger, "the list of appliances", ex.Message);
            return new ListUnread();
        }
    }

    private static bool ConcernsOnlyTheRead(HomeConnectException failure)
        => !failure.FromSignIn
           && failure.Failure is HomeConnectFailure.Unclear or HomeConnectFailure.Unreachable or HomeConnectFailure.Refused;

    private async Task<ReadResult> ReadApplianceAsync(ApplianceJob job, CancellationToken live)
    {
        try
        {
            var known = job.Known
                ?? (ApplianceInfo.Read(await api.ReadAsync(HomeConnectRoute.Of(job.ApplianceId), live).ConfigureAwait(false)) is { } info
                    ? new ApplianceSnapshot(info)
                    : throw new HomeConnectException(HomeConnectFailure.Unclear, "Home Connect gave an answer the plugin cannot read."));
            return await ReadPartsAsync(job, job.Only is null ? known.WithoutValues() : known, live).ConfigureAwait(false);
        }
        catch (HomeConnectException ex) when (ex.ApplianceIsOffline)
        {
            return new ApplianceOffline(job);
        }
        catch (HomeConnectException ex) when (ConcernsOnlyTheRead(ex))
        {
            LogUnread(logger, job.Known?.Info.Name ?? "an appliance", ex.Message);
            return new ApplianceUnread(job);
        }
    }

    private async Task<ApplianceRead> ReadPartsAsync(ApplianceJob job, ApplianceSnapshot known, CancellationToken live)
    {
        var snapshot = known with { Parts = known.Parts.Clear() };
        if (await ReadPartAsync(job, known, SettingsPart, live).ConfigureAwait(false) is { } settings)
        {
            snapshot = snapshot.WithPart(SettingsPart).WithSettings(Items(settings, "settings"));
        }

        var startedAt = job.Only is null ? api.LastReadSentAt : job.QueuedAt;
        snapshot = await CompleteSettingsAsync(snapshot, live).ConfigureAwait(false);
        if (await ReadPartAsync(job, known, StatusPart, live).ConfigureAwait(false) is { } status)
        {
            snapshot = await CompleteStatusAsync(snapshot.WithPart(StatusPart).WithStatus(Items(status, "status")), live).ConfigureAwait(false);
        }

        var programsAt = startedAt;
        if (ApplianceKeys.TypesWithPrograms.Contains(snapshot.Info.Type)
            && await ReadPartAsync(job, known, ProgramsPart, live).ConfigureAwait(false) is { } programs)
        {
            programsAt = api.LastReadSentAt;
            snapshot = await CompleteOptionsAsync(WithPrograms(snapshot.WithPart(ProgramsPart), programs), live).ConfigureAwait(false);
        }

        if (await ReadPartAsync(job, known, CommandsPart, live).ConfigureAwait(false) is { } commands)
        {
            snapshot = snapshot.WithPart(CommandsPart) with
            {
                Commands = HomeConnectJson.List(commands, "commands")
                    .Select(command => HomeConnectJson.Member(command, "key").Text()).OfType<string>()
                    .ToImmutableHashSet(StringComparer.Ordinal),
            };
        }

        var refused = known.Parts.Where(job.Wants).ToImmutableHashSet(StringComparer.Ordinal).Except(snapshot.Parts);
        return new ApplianceRead(job, snapshot with
        {
            IsRead = true,
            Online = true,
            ProgramIsKnown = !refused.Contains(ProgramsPart),
            Parts = known.Parts.Union(snapshot.Parts),
            Refused = refused,
        }, startedAt, programsAt);
    }

    private async Task<JsonElement?> ReadPartAsync(ApplianceJob job, ApplianceSnapshot known, string part, CancellationToken live)
        => job.Wants(part) ? await TryReadAsync(known, part, live).ConfigureAwait(false) : null;

    private async Task<ApplianceSnapshot> CompleteStatusAsync(ApplianceSnapshot snapshot, CancellationToken live)
        => snapshot.Status.GetValueOrDefault(ApplianceKeys.CavityTemperature) is { Unit: null }
           && await ReadItemAsync(snapshot, $"/status/{ApplianceKeys.CavityTemperature}", live).ConfigureAwait(false) is { } cavity
            ? snapshot.WithStatus([cavity])
            : snapshot;

    private async Task<ApplianceSnapshot> CompleteOptionsAsync(ApplianceSnapshot snapshot, CancellationToken live)
        => ApplianceClimate.Is(snapshot) && snapshot.CurrentProgram is { } program && ApplianceKeys.IsKey(program)
           && await OptionsAsync(snapshot, program, live).ConfigureAwait(false) is { } options
            ? snapshot with { Options = options }
            : snapshot;

    private async Task<ApplianceSnapshot> CompleteSettingsAsync(ApplianceSnapshot snapshot, CancellationToken live)
    {
        var limited = ApplianceTemperatures.Zones.Select(zone => zone.SettingKey).Prepend(ApplianceKeys.PowerState);
        foreach (var key in limited)
        {
            if (snapshot.Settings.GetValueOrDefault(key) is not { Limits: null } setting)
            {
                continue;
            }

            var complete = await ReadItemAsync(snapshot, $"/settings/{key}", live).ConfigureAwait(false) ?? setting;
            snapshot = snapshot.WithSettings([complete with { Limits = complete.Limits ?? ItemLimits.Unknown }]);
        }

        return snapshot;
    }

    private ApplianceSnapshot WithPrograms(ApplianceSnapshot snapshot, JsonElement programs)
    {
        var items = new List<ApplianceItem>();
        JsonElement? current = null;
        foreach (var (name, key) in new[] { ("selected", ApplianceKeys.SelectedProgram), ("active", ApplianceKeys.ActiveProgram) })
        {
            if (HomeConnectJson.Member(programs, name) is { } program
                && HomeConnectJson.Member(program, "key") is { ValueKind: JsonValueKind.String } value)
            {
                items.Add(new ApplianceItem(key, value, null, null, null));
                current = program;
            }
        }

        if (current is { } running)
        {
            items.AddRange(HomeConnectJson.List(running, "options").Select(ApplianceItem.Read).OfType<ApplianceItem>());
        }

        return snapshot.WithEvents(items, clock.GetUtcNow()) with
        {
            Programs = [.. HomeConnectJson.List(programs, "programs").Select(ReadProgram).OfType<ProgramEntry>()],
        };
    }

    private static ProgramEntry? ReadProgram(JsonElement program)
    {
        var limits = HomeConnectJson.Member(program, "constraints") ?? default;
        return HomeConnectJson.Member(program, "key").Text() is { } key
            ? new ProgramEntry(
                key, HomeConnectJson.Member(limits, "execution").Text(), HomeConnectJson.Member(limits, "available").Flag() is not false)
            : null;
    }

    private async Task<OptionsRead?> ReadOptionsAsync(OptionsJob job, CancellationToken live)
    {
        try
        {
            return new OptionsRead(job, await OptionsAsync(job.Known, job.Program, live).ConfigureAwait(false)
                ?? ImmutableDictionary<string, ApplianceItem>.Empty);
        }
        catch (HomeConnectException ex) when (ConcernsOnlyTheRead(ex))
        {
            LogUnread(logger, job.Known.Info.Name, ex.Message);
            return null;
        }
    }

    private async Task<ImmutableDictionary<string, ApplianceItem>?> OptionsAsync(
        ApplianceSnapshot snapshot, string program, CancellationToken live)
    {
        if (_programOptions.TryGetValue((snapshot.Info.Id, program), out var options))
        {
            return options;
        }

        if (await TryReadAsync(snapshot, $"/programs/available/{program}", live).ConfigureAwait(false) is not { } definition)
        {
            return null;
        }

        options = Items(definition, "options").DistinctBy(option => option.Key)
            .ToImmutableDictionary(option => option.Key, StringComparer.Ordinal);
        _programOptions[(snapshot.Info.Id, program)] = options;
        return options;
    }

    private static List<ApplianceItem> Items(JsonElement answer, string list)
        => HomeConnectJson.List(answer, list).Select(ApplianceItem.Read).OfType<ApplianceItem>().ToList();

    private async Task<ApplianceItem?> ReadItemAsync(ApplianceSnapshot snapshot, string resource, CancellationToken live)
        => await TryReadAsync(snapshot, resource, live).ConfigureAwait(false) is { } answer ? ApplianceItem.Read(answer) : null;

    private async Task<JsonElement?> TryReadAsync(ApplianceSnapshot snapshot, string resource, CancellationToken live)
    {
        try
        {
            return await api.ReadAsync(HomeConnectRoute.Of(snapshot.Info.Id, resource), live).ConfigureAwait(false);
        }
        catch (HomeConnectException ex) when (ex is { Failure: HomeConnectFailure.Refused, ApplianceIsOffline: false, FromSignIn: false })
        {
            LogPartRefused(logger, snapshot.Info.Name, resource, ex.Message);
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Home Connect does not give {Resource} of {Appliance}, so it is left out: {Reason}")]
    private static partial void LogPartRefused(ILogger logger, string appliance, string resource, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Reading {Appliance} failed: {Reason}")]
    private static partial void LogUnread(ILogger logger, string appliance, string reason);
}
