using System.Globalization;
using System.Security.Cryptography;
using AppleTvControlLibrary.Auth;
using AppleTvControlLibrary.Opack;
using AppleTvControlLibrary.Protocol;

namespace Reeve.Plugins.AppleTv.Links;

internal sealed class CompanionLink : ICompanionLink, ICompanionProtocolListener
{
    internal const string ControllerName = "Reeve";
    private const string ControllerModel = "iPhone10,6";
    private const string MediaControlEvent = "_iMC";
    private const string VolumeField = "_vol";
    private const string SkipField = "_skpS";

    private static readonly TimeSpan FirstVolumeWait = TimeSpan.FromSeconds(2);

    private readonly CompanionChannel channel;
    private readonly CompanionApi api;
    private readonly ICompanionProtocolListener inner;
    private readonly TaskCompletionSource capabilitiesKnown = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private double? volume;

    private CompanionLink(CompanionChannel channel, HapCredentials credentials)
    {
        this.channel = channel;
        var identity = SHA256.HashData(credentials.ClientId);
        api = new CompanionApi(
            channel.Protocol, credentials,
            stableIdentifier: Convert.ToHexStringLower(identity.AsSpan(0, 6)),
            deviceId: string.Join(':', identity.Skip(6).Take(6).Select(b => b.ToString("X2", CultureInfo.InvariantCulture))),
            model: ControllerModel, name: ControllerName);
        inner = api;
        channel.Protocol.Listener = this;
    }

    public event Action? Changed;

    public Task Closed => channel.Closed;

    public SystemStatus Status => api.CurrentSystemStatus;

    public double? Volume => volume;

    public bool? KeyboardFocused => api.TextFocusState switch
    {
        KeyboardFocusState.Focused => true,
        KeyboardFocusState.Unfocused => false,
        _ => null,
    };

    public IReadOnlyDictionary<string, string> Apps { get; private set; } = new Dictionary<string, string>();

    public static async Task<CompanionLink> OpenAsync(
        string host, int port, HapCredentials credentials, TimeSpan timeout, CancellationToken cancellationToken)
    {
        var channel = await CompanionChannel.OpenAsync(host, port, timeout, cancellationToken).ConfigureAwait(false);
        try
        {
            await using var abort = cancellationToken.Register(() => channel.Connection.Fault(new OperationCanceledException()))
                .ConfigureAwait(false);
            await CompanionHandshake.VerifyAsync(channel, credentials, cancellationToken).ConfigureAwait(false);
            var link = new CompanionLink(channel, credentials);
            await link.StartAsync(cancellationToken).ConfigureAwait(false);
            return link;
        }
        catch (Exception ex)
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw ex switch
            {
                AppleTvIdentityException => AppleTvUnreachableException.OtherDevice(host, ex),
                AuthenticationException => new AppleTvPairingRefusedException("Companion", ex),
                ProtocolException => new AppleTvUnreachableException($"The Apple TV at {host} did not open a Companion session.", ex),
                _ => ex,
            };
        }
    }

    private async Task StartAsync(CancellationToken cancellationToken)
    {
        await api.ConnectAsync().ConfigureAwait(false);
        await capabilitiesKnown.Task.WaitAsync(FirstVolumeWait, cancellationToken)
            .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await ReadAppsAsync(cancellationToken).ConfigureAwait(false);
        if (channel.Connection.IsFaulted) throw new ProtocolException("The connection closed while the session was opening.");
    }

    public async Task ReadAppsAsync(CancellationToken cancellationToken)
    {
        try
        {
            Apps = await api.AppListAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (ProtocolException)
        {
        }
    }

    public void EventReceived(string eventName, Dictionary<object, object?> data)
    {
        inner.EventReceived(eventName, data);
        if (eventName == MediaControlEvent) _ = RefreshVolumeAsync();
        else Changed?.Invoke();
    }

    private async Task RefreshVolumeAsync()
    {
        try
        {
            volume = api.IsVolumeControlSupported ? await ReadVolumeAsync().ConfigureAwait(false) : null;
        }
        catch (ProtocolException)
        {
            volume = null;
        }

        capabilitiesKnown.TrySetResult();
        Changed?.Invoke();
    }

    private async Task<double?> ReadVolumeAsync()
    {
        var answer = await api.MediaControlCommandAsync(MediaControlCommand.GetVolume).ConfigureAwait(false);
        return answer.GetValueOrDefault(VolumeField) switch
        {
            double fraction => fraction * 100,
            float fraction => fraction * 100,
            SizedInteger whole => whole.Value * 100,
            long whole => whole * 100,
            _ => null,
        };
    }

    public async Task PressAsync(HidCommand key, TimeSpan hold, CancellationToken cancellationToken)
    {
        try
        {
            await api.SendHidCommandAsync(down: true, key).WaitAsync(cancellationToken).ConfigureAwait(false);
            if (hold > TimeSpan.Zero) await Task.Delay(hold, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        catch
        {
            _ = LetGoAsync(key);
            throw;
        }

        await ReleaseAsync(key, cancellationToken).ConfigureAwait(false);
    }

    private async Task LetGoAsync(HidCommand key) =>
        await api.SendHidCommandAsync(down: false, key).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);

    public Task ReleaseAsync(HidCommand key, CancellationToken cancellationToken) =>
        api.SendHidCommandAsync(down: false, key).WaitAsync(cancellationToken);

    public Task ControlMediaAsync(MediaControlCommand command, CancellationToken cancellationToken) =>
        api.MediaControlCommandAsync(command).WaitAsync(cancellationToken);

    public Task SkipAsync(double seconds, CancellationToken cancellationToken) =>
        api.MediaControlCommandAsync(MediaControlCommand.SkipBy, new Dictionary<string, object?> { [SkipField] = seconds })
            .WaitAsync(cancellationToken);

    public Task SetVolumeAsync(double percent, CancellationToken cancellationToken) =>
        api.SetVolumeAsync(percent).WaitAsync(cancellationToken);

    public Task LaunchAsync(string bundleIdOrUrl, CancellationToken cancellationToken) =>
        api.LaunchAppAsync(bundleIdOrUrl).WaitAsync(cancellationToken);

    public async Task<bool> EnterTextAsync(string text, bool replace, CancellationToken cancellationToken) =>
        await api.TextInputCommandAsync(text, clearPreviousInput: replace).WaitAsync(cancellationToken).ConfigureAwait(false) is not null;

    public ValueTask DisposeAsync() => channel.DisposeAsync();
}
