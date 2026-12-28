using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;

namespace Reeve.Plugins.DenonAvr;

internal enum DenonAvrPlaybackEffect { None, Resumed, Paused }

internal sealed record DenonAvrSoundModeStep(int RequestIndex, string Mode, bool ChangesReport);

internal sealed record DenonAvrCommandPlan(
    IReadOnlyList<DenonAvrRequest> Requests, DenonAvrPlaybackEffect Playback, bool? Power, string? Source, DenonAvrSoundModeStep? SoundMode,
    IReadOnlyList<DenonAvrExpectation> Expected)
{
    public bool SetsPowerOrSource => Power is not null || Source is not null;
}

internal static class DenonAvrCommandTranslator
{
    private const string DirectPath = "/goform/formiPhoneAppDirect.xml?";
    private const string TrackPath = "/NetAudio/index.put.asp";

    private static readonly WireMap<string> TransportWire = WireMap.Tokens(MediaPlayerCommandTokens.All)
        .Map(MediaPlayerCommandTokens.Play, "NS9A")
        .Map(MediaPlayerCommandTokens.Pause, "NS9B")
        .Map(MediaPlayerCommandTokens.Stop, "NS9C")
        .Map(MediaPlayerCommandTokens.Next, "CurDown")
        .Map(MediaPlayerCommandTokens.Previous, "CurUp")
        .Build();

    public static DenonAvrCommandPlan Translate(DeviceCommand command, DenonAvrZoneState state)
    {
        var reader = new DeviceCommandReader(command);
        var zone = state.Zone.ToString(CultureInfo.InvariantCulture);
        var requests = new List<DenonAvrRequest>();
        var playback = DenonAvrPlaybackEffect.None;
        DenonAvrSoundModeStep? step = null;
        var expected = new List<DenonAvrExpectation>();

        var power = reader.GetToggle("mediaplayer.isOn");
        if (power is { } on)
        {
            requests.Add(new DenonAvrRequest($"/goform/formiPhoneAppPower.xml?{zone}+{(on ? "PowerOn" : "PowerStandby")}"));
            expected.Add(DenonAvrExpectation.Power(on));
        }

        var sourceName = reader.GetOpenEnumText("mediaplayer.source");
        if (sourceName is not null)
        {
            requests.Add(Source(sourceName, state));
            expected.Add(DenonAvrExpectation.Source(sourceName, state.Sources));
            if (state.IsMain) playback = DenonAvrPlaybackEffect.Resumed;
        }

        if (reader.GetNumber("mediaplayer.volume") is { } percent)
        {
            var decibel = DenonAvrZoneState.ToDecibel(percent);
            requests.Add(new DenonAvrRequest(string.Create(CultureInfo.InvariantCulture,
                $"/goform/formiPhoneAppVolume.xml?{zone}+{decibel:F1}")));
            expected.Add(DenonAvrExpectation.Volume(decibel));
        }

        if (reader.GetToggle("mediaplayer.isMuted") is { } muted)
        {
            requests.Add(new DenonAvrRequest($"/goform/formiPhoneAppMute.xml?{zone}+{(muted ? "MuteOn" : "MuteOff")}"));
            expected.Add(DenonAvrExpectation.Mute(muted));
        }

        var playsSomething = false;
        if (reader.GetToken("mediaplayer.command") is { } token)
        {
            playsSomething = true;
            requests.Add(Transport(token, reader, state));
            playback = token == MediaPlayerCommandTokens.Pause ? DenonAvrPlaybackEffect.Paused : DenonAvrPlaybackEffect.Resumed;
        }

        if (reader.GetOpenEnumText("mediaplayer.soundMode") is { } soundMode)
        {
            var steps = SoundMode(soundMode, state);
            requests.AddRange(steps);
            var mode = soundMode.Trim().ToUpperInvariant();
            if (power is not false && DenonAvrSoundModes.CanBeVerified(mode))
                step = new DenonAvrSoundModeStep(requests.Count - 1, mode, ChangesReport: steps.Count > 1 || playsSomething);
        }

        if (requests.Count == 0)
            throw new InvalidOperationException("The command carries no value a Denon or Marantz receiver accepts.");
        if (power is false) expected.RemoveAll(e => e.Name != DenonAvrExpectation.PowerName);
        return new DenonAvrCommandPlan(requests, playback, power, sourceName, step, expected);
    }

    private static DenonAvrRequest Source(string requested, DenonAvrZoneState state)
    {
        var source = state.Sources.FindByName(requested) ?? throw new InvalidOperationException(
            $"'{requested}' is not one of the sources of this zone: {string.Join(", ", state.Sources.Names)}.");
        var prefix = state.IsMain ? "SI" : string.Create(CultureInfo.InvariantCulture, $"Z{state.Zone}");
        return new DenonAvrRequest(DirectPath + prefix + source.SelectCode);
    }

    private static IReadOnlyList<DenonAvrRequest> SoundMode(string requested, DenonAvrZoneState state)
    {
        if (!state.HasSoundMode)
            throw new InvalidOperationException("Only the main zone of a receiver that reports its sound mode takes a sound mode.");
        var mode = requested.Trim().ToUpperInvariant();
        if (!DenonAvrSoundModes.Selectable.Contains(mode, StringComparer.Ordinal))
            throw new InvalidOperationException(
                $"'{requested}' is not a sound mode a receiver can be set to: {string.Join(", ", DenonAvrSoundModes.Selectable)}.");

        if (mode == DenonAvrSoundModes.AllZoneStereo)
            return [new DenonAvrRequest(DirectPath + "MNZST ON")];
        var select = new DenonAvrRequest(DirectPath + "MS" + mode);
        return state.SoundMode == DenonAvrSoundModes.AllZoneStereo
            ? [new DenonAvrRequest(DirectPath + "MNZST OFF"), select]
            : [select];
    }

    private static DenonAvrRequest Transport(string token, DeviceCommandReader reader, DenonAvrZoneState state)
    {
        if (!state.HasTransport || !state.NetworkAudioSelected)
            throw new InvalidOperationException(
                "Play, pause, stop, next and previous work only in the main zone while a network audio source is selected.");
        if (!DenonAvrStateMapper.CommandTokens(state).Contains(token, StringComparer.Ordinal))
            throw new InvalidOperationException($"This receiver has no '{token}' command on its local interface.");

        var wire = reader.GetTokenWire("mediaplayer.command", TransportWire)!;
        if (token is not (MediaPlayerCommandTokens.Next or MediaPlayerCommandTokens.Previous))
            return new DenonAvrRequest(DirectPath + wire);
        return new DenonAvrRequest(TrackPath, new Dictionary<string, string>
        {
            ["cmd0"] = "PutNetAudioCommand/" + wire,
            ["cmd1"] = "aspMainZone_WebUpdateStatus/",
            ["ZoneName"] = "MAIN ZONE",
        });
    }
}
