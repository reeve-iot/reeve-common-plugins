using Reeve.Plugins.Shared.Onvif;

namespace Reeve.Plugins.Onvif.Camera;

internal sealed class CameraReader(OnvifCameraClient client, string? wantedProfile)
{
    private const string PreferredEncoding = "H264";

    public async Task<CameraDescription> DescribeAsync(
        CameraDescription? before, string? chosen, CancellationToken cancellationToken)
    {
        await client.ReadClockAsync(cancellationToken).ConfigureAwait(false);
        var services = await client.GetServicesAsync(cancellationToken).ConfigureAwait(false);
        var reading = new Reading();
        var profiles = await reading.OptionalAsync<IReadOnlyList<VideoProfile>>("its media profiles", before?.Profiles,
            async () => await client.GetProfilesAsync(services, cancellationToken).ConfigureAwait(false),
            accessIsVital: true).ConfigureAwait(false) ?? [];
        var video = Pick(profiles, chosen);
        var information = await reading.OptionalAsync("its device information", before?.Information,
            async () => await client.GetInformationAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false);
        var ptz = await ReadPtzAsync(services, profiles, video, before, reading, cancellationToken).ConfigureAwait(false);
        var position = services.Ptz is { } service && ptz is { HasPosition: true }
            ? await ReadPositionAsync(service, ptz, cancellationToken).ConfigureAwait(false)
            : null;
        var relays = await reading.OptionalAsync("its relay outputs", before?.Relays,
            async () => await client.GetRelaysAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false) ?? [];
        return new CameraDescription(
            services, information, profiles, video, ptz, position, relays, reading.Unread, reading.Incomplete);
    }

    public VideoProfile? Pick(IReadOnlyList<VideoProfile> profiles, string? chosen) =>
        wantedProfile is null
            ? profiles.OrderByDescending(p => p.Token == chosen)
                .ThenByDescending(p => p.Encoding == PreferredEncoding)
                .ThenByDescending(p => p.Encoding is not null)
                .ThenByDescending(p => (long)p.Width * p.Height)
                .ThenBy(p => p.Token, StringComparer.Ordinal)
                .FirstOrDefault()
            : profiles.FirstOrDefault(p => p.Token == wantedProfile)
                ?? profiles.FirstOrDefault(p => string.Equals(p.Name, wantedProfile, StringComparison.OrdinalIgnoreCase));

    private async Task<PtzOffer?> ReadPtzAsync(
        CameraServices services, IReadOnlyList<VideoProfile> profiles, VideoProfile? video, CameraDescription? before,
        Reading reading, CancellationToken cancellationToken)
    {
        var movable = video is { HasPtz: true }
            ? video
            : profiles.FirstOrDefault(p => p.HasPtz && video is not null && p.Source == video.Source);
        return services.Ptz is { } service && movable is not null
            ? await reading.OptionalAsync("its pan, tilt and zoom", before?.Ptz,
                async () => await client.GetPtzAsync(service, movable, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false)
            : null;
    }

    private async Task<PtzPosition?> ReadPositionAsync(Uri service, PtzOffer ptz, CancellationToken cancellationToken)
    {
        try
        {
            return await client.GetPositionAsync(service, ptz.ProfileToken, cancellationToken).ConfigureAwait(false);
        }
        catch (OnvifException)
        {
            return null;
        }
    }

    private sealed class Reading
    {
        private readonly List<string> _unread = [];

        public IReadOnlyList<string> Unread => _unread;

        public bool Incomplete { get; private set; }

        public async Task<T?> OptionalAsync<T>(string what, T? before, Func<Task<T?>> read, bool accessIsVital = false)
            where T : class
        {
            try
            {
                return await read().ConfigureAwait(false);
            }
            catch (OnvifAccessException) when (!accessIsVital)
            {
                _unread.Add($"{what} (the account may not read it)");
            }
            catch (OnvifRefusedException)
            {
                if (before is not null)
                {
                    _unread.Add(what);
                }
            }
            catch (OnvifException ex) when (ex is not OnvifAccessException)
            {
                _unread.Add(what);
                Incomplete = true;
            }

            return before;
        }
    }
}
