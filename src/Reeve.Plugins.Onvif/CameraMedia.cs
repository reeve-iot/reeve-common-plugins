using System.Net.Http.Headers;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions.Cameras;
using Reeve.Plugins.Onvif.Camera;
using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif;

internal sealed partial class CameraMedia(
    OnvifCameraClient client, CameraMemory memory, SignInPause signIn, OnvifEndpoint endpoint, string? wantedProfile, HttpClient http, ILogger logger, TimeProvider clock,
    OnvifTimings timings)
{
    private readonly CameraReader _reader = new(client, wantedProfile);
    private readonly SemaphoreSlim _work = new(1, 1);

    private volatile Choice? _choice;
    private volatile Still? _still;

    private sealed record Choice(CameraServices Services, VideoProfile? Video, DateTimeOffset Until);

    private sealed record Still(string Profile, CameraMediaOrigin? Origin, DateTimeOffset Until);

    public void Learn(CameraDescription camera) =>
        _choice = new Choice(camera.Services, camera.Video, clock.GetUtcNow() + (timings.Media * 2));

    public void Forget() => _choice = null;

    public Task<CameraPlaneIngest?> StreamAsync(CancellationToken cancellationToken) =>
        AskAsync(async (choice, video) =>
        {
            if (await client.GetStreamAsync(choice.Services, video, cancellationToken).ConfigureAwait(false) is { } address)
            {
                return CameraPlaneIngest.Pull(address, endpoint.Username, endpoint.Password);
            }

            LogNoStream(logger, video.Name);
            return null;
        }, cancellationToken);

    public Task<CameraMediaOrigin?> StillAsync(CancellationToken cancellationToken) =>
        AskAsync(async (choice, video) =>
        {
            if (_still is { } known && known.Profile == video.Token && known.Until > clock.GetUtcNow())
            {
                return known.Origin;
            }

            var address = await client.GetSnapshotAsync(choice.Services, video, cancellationToken).ConfigureAwait(false);
            var origin = address is not null && await IsOpenAsync(address, cancellationToken).ConfigureAwait(false)
                ? new CameraMediaOrigin(new Uri(address.GetLeftPart(UriPartial.Authority)), address.PathAndQuery, MseStreamPath: null)
                : null;
            _still = new Still(video.Token, origin, clock.GetUtcNow() + timings.Media);
            return origin;
        }, cancellationToken);

    private async Task<T?> AskAsync<T>(Func<Choice, VideoProfile, Task<T?>> ask, CancellationToken cancellationToken) where T : class
    {
        await _work.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (signIn.Left > TimeSpan.Zero)
            {
                return null;
            }

            var choice = await ChooseAsync(cancellationToken).ConfigureAwait(false);
            return choice.Video is { } video ? await ask(choice, video).ConfigureAwait(false) : null;
        }
        catch (OnvifException ex)
        {
            _choice = null;
            LogNoAnswer(logger, ex.Message);
            return null;
        }
        finally
        {
            _work.Release();
        }
    }

    private async Task<Choice> ChooseAsync(CancellationToken cancellationToken)
    {
        if (_choice is { } known && known.Until > clock.GetUtcNow())
        {
            return known;
        }

        try
        {
            return await ReadChoiceAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OnvifAccessException)
        {
            signIn.Begin();
            throw;
        }
    }

    private async Task<Choice> ReadChoiceAsync(CancellationToken cancellationToken)
    {
        await client.ReadClockAsync(cancellationToken).ConfigureAwait(false);
        var services = await client.GetServicesAsync(cancellationToken).ConfigureAwait(false);
        var profiles = await client.GetProfilesAsync(services, cancellationToken).ConfigureAwait(false);
        var video = await IsKnownAsync(cancellationToken).ConfigureAwait(false)
            ? _reader.Pick(profiles, await memory.GetProfileAsync(cancellationToken).ConfigureAwait(false))
            : null;
        var choice = new Choice(services, video, clock.GetUtcNow() + timings.Media);
        _choice = choice;
        return choice;
    }

    private async Task<bool> IsKnownAsync(CancellationToken cancellationToken)
    {
        DeviceInformation? information = null;
        try
        {
            information = await client.GetInformationAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OnvifException ex) when (ex is not OnvifUnansweredException)
        {
        }

        return await memory.MatchAsync(information, cancellationToken).ConfigureAwait(false) != CameraMatch.Another;
    }

    private async Task<bool> IsOpenAsync(Uri address, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timings.Request);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            return response.IsSuccessStatusCode && IsPicture(response.Content.Headers.ContentType);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return false;
        }
    }

    private static bool IsPicture(MediaTypeHeaderValue? type) =>
        type?.MediaType?.StartsWith("image/", StringComparison.OrdinalIgnoreCase) is true;

    [LoggerMessage(Level = LogLevel.Warning, Message = "The camera gave no usable RTSP address for its profile {Profile}.")]
    private static partial void LogNoStream(ILogger logger, string profile);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The camera's picture address could not be read: {Reason}")]
    private static partial void LogNoAnswer(ILogger logger, string reason);
}
