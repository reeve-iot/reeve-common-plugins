using System.Collections.Concurrent;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Plugins.AndroidTvRemote.Protocol;

namespace Reeve.Plugins.AndroidTvRemote.Pairing;

internal sealed record PairedTv(string Certificate, string TvFingerprint, string DeviceId, string? Name, string? Model);

internal sealed record CodeOutcome(ConfigFlowResult? Answer, PairedTv? Paired);

internal sealed class PairingDesk
{
    public const string CodeStepId = "code";
    public const string CodeField = "code";

    private readonly ConcurrentDictionary<string, OpenPairing> open = new(StringComparer.Ordinal);

    public TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(10);

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public TvPorts Ports { get; init; } = TvPorts.Default;

    public TvLinkTimes Times { get; init; } = TvLinkTimes.Default;

    public async Task<ConfigFlowResult> ShowCodeAsync(string flowId, string host, string? reason, CancellationToken cancellationToken)
    {
        await EndAsync(flowId).ConfigureAwait(false);
        var pairing = new OpenPairing();
        open[flowId] = pairing;
        try
        {
            await pairing.HoldAsync(await PairingSession.ShowCodeAsync(host, Ports, Times, Clock, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        }
        catch
        {
            await RemoveAsync(flowId, pairing).ConfigureAwait(false);
            throw;
        }

        _ = ExpireAsync(flowId, pairing);
        return new ConfigFlowResult.NextStep(ConfigFlowStep.Form(
            CodeStepId, "Code on the TV",
            [new PluginConfigField(CodeField, "Code", PluginConfigFieldType.Text, true, false, null, "The six characters on the screen of the TV: digits and the letters A to F.")],
            $"{reason} The TV shows a code. Enter it here.".TrimStart()));
    }

    public async Task<CodeOutcome> EnterCodeAsync(string flowId, string host, string? entered, bool readsCurrentApp, CancellationToken cancellationToken)
    {
        var code = string.Concat((entered ?? "").Where(c => !char.IsWhiteSpace(c)));
        if (code.Length != PairingSession.CodeLength || !code.All(char.IsAsciiHexDigit))
            return Ask("The code has six characters: digits and the letters A to F.");
        if (open.GetValueOrDefault(flowId)?.Session is not { } session)
            return await ShowAnotherAsync("Reeve did not hold the pairing any more: it expired, or its process was stopped or changed. Use the new code.").ConfigureAwait(false);
        if (!session.Matches(code)) return Ask("That is not the code the TV shows. Compare it with the screen and correct it.");

        try
        {
            await session.FinishAsync(code, cancellationToken).ConfigureAwait(false);
        }
        catch (TvLinkLostException ex)
        {
            return await ShowAnotherAsync($"The TV did not finish the pairing. {ex.Message} Use the new code.").ConfigureAwait(false);
        }

        await EndAsync(flowId).ConfigureAwait(false);
        return new CodeOutcome(null, await MeetAsync(host, session.Certificate, readsCurrentApp, cancellationToken).ConfigureAwait(false));

        async Task<CodeOutcome> ShowAnotherAsync(string reason) =>
            new(await ShowCodeAsync(flowId, host, reason, cancellationToken).ConfigureAwait(false), null);
    }

    public async Task<bool> IsAtAsync(string host, string tvFingerprint, CancellationToken cancellationToken)
    {
        using var stranger = ClientCertificate.TryRead(ClientCertificate.Create())!;
        try
        {
            var channel = await TvChannel.OpenAsync(host, Ports.Remote, stranger, tvFingerprint, Times.Connect, Clock, cancellationToken).ConfigureAwait(false);
            await channel.DisposeAsync().ConfigureAwait(false);
            return true;
        }
        catch (TvForgotReeveException)
        {
            return true;
        }
        catch (OtherTvException)
        {
            return false;
        }
    }

    public async Task EndAsync(string flowId)
    {
        if (open.TryRemove(flowId, out var pairing)) await pairing.DisposeAsync().ConfigureAwait(false);
    }

    private async Task<PairedTv> MeetAsync(string host, string certificate, bool readsCurrentApp, CancellationToken cancellationToken)
    {
        using var client = ClientCertificate.TryRead(certificate)!;
        await using var link = await RemoteLink.ConnectAsync(
            new TvPairing(host, client, null, readsCurrentApp), Ports, Times, Clock, cancellationToken).ConfigureAwait(false);
        return new PairedTv(
            certificate, link.TvFingerprint, TvIdentity.DeviceIdOf(link.TvCertificate), TvIdentity.NameOf(link.TvCertificate),
            string.Join(' ', new[] { link.Vendor, link.Model }.Where(part => !string.IsNullOrWhiteSpace(part))) is { Length: > 0 } model ? model : null);
    }

    private async Task ExpireAsync(string flowId, OpenPairing pairing)
    {
        await pairing.Ended.WaitAsync(Lifetime, Clock).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await RemoveAsync(flowId, pairing).ConfigureAwait(false);
    }

    private async Task RemoveAsync(string flowId, OpenPairing pairing)
    {
        open.TryRemove(KeyValuePair.Create(flowId, pairing));
        await pairing.DisposeAsync().ConfigureAwait(false);
    }

    private static CodeOutcome Ask(string message) => new(new ConfigFlowResult.Retry(message), null);

    private sealed class OpenPairing : IAsyncDisposable
    {
        private readonly Lock gate = new();
        private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private PairingSession? session;

        public PairingSession? Session => Volatile.Read(ref session);

        public Task Ended => ended.Task;

        public async Task HoldAsync(PairingSession shown)
        {
            lock (gate)
            {
                if (!ended.Task.IsCompleted)
                {
                    session = shown;
                    return;
                }
            }

            await shown.DisposeAsync().ConfigureAwait(false);
            throw new TvUnreachableException("The pairing was ended before the TV showed its code. Start again.");
        }

        public async ValueTask DisposeAsync()
        {
            lock (gate) ended.TrySetResult();
            if (Interlocked.Exchange(ref session, null) is { } held) await held.DisposeAsync().ConfigureAwait(false);
        }
    }
}
