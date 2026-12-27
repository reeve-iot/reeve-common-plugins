using AppleTvControlLibrary.Mrp.Protobuf;
using AppleTvControlLibrary.Protocol;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAuthoring.Commands;
using Reeve.Plugins.AppleTv.Links;

namespace Reeve.Plugins.AppleTv;

internal static class AppleTvCommandPlan
{
    private static readonly WireMap<string> CompanionCommands = WireMap.Tokens(MediaPlayerCommandTokens.All)
        .Map(MediaPlayerCommandTokens.Play, nameof(MediaControlCommand.Play))
        .Map(MediaPlayerCommandTokens.Pause, nameof(MediaControlCommand.Pause))
        .Map(MediaPlayerCommandTokens.Next, nameof(MediaControlCommand.NextTrack))
        .Map(MediaPlayerCommandTokens.Previous, nameof(MediaControlCommand.PreviousTrack))
        .Build();

    private static readonly WireMap<string> NowPlayingCommands = WireMap.Tokens(MediaPlayerCommandTokens.All)
        .Map(MediaPlayerCommandTokens.Play, nameof(Command.Play))
        .Map(MediaPlayerCommandTokens.Pause, nameof(Command.Pause))
        .Map(MediaPlayerCommandTokens.Stop, nameof(Command.Stop))
        .Map(MediaPlayerCommandTokens.Next, nameof(Command.NextTrack))
        .Map(MediaPlayerCommandTokens.Previous, nameof(Command.PreviousTrack))
        .Build();

    public static IReadOnlyList<Func<CancellationToken, Task>> For(DeviceCommand command, AppleTvSession session)
    {
        var reader = new DeviceCommandReader(command);
        var steps = new List<Func<CancellationToken, Task>>();
        if (reader.GetToggle(AppleTvDeviceModel.IsOnKey) is { } on) steps.Add(Power(on, session));
        if (reader.GetOpenEnumText(AppleTvDeviceModel.SourceKey) is { } source) steps.Add(Launch(source, session));
        if (reader.Has(AppleTvDeviceModel.CommandKey)) steps.Add(Transport(reader, session));
        if (reader.GetNumber(AppleTvDeviceModel.PositionKey) is { } position) steps.Add(Seek(position, session));
        if (reader.GetNumber(AppleTvDeviceModel.VolumeKey) is { } volume) steps.Add(Volume(Math.Clamp(volume, 0, 100), session));
        return steps.Count > 0 ? steps : throw new InvalidOperationException("The command carries no value an Apple TV accepts.");
    }

    private static Func<CancellationToken, Task> Power(bool on, AppleTvSession session)
    {
        if (on) return ct => session.Companion.ReleaseAsync(HidCommand.Wake, ct);
        return ct => session.Companion.Status is SystemStatus.Asleep ? Task.CompletedTask : session.Companion.ReleaseAsync(HidCommand.Sleep, ct);
    }

    private static Func<CancellationToken, Task> Launch(string source, AppleTvSession session) =>
        AppleTvDeviceModel.AppIdsByName(session.Companion.Apps).TryGetValue(source, out var app)
            ? ct => session.Companion.LaunchAsync(app, ct)
            : throw new InvalidOperationException($"The Apple TV lists no app named '{source}'.");

    private static Func<CancellationToken, Task> Transport(DeviceCommandReader reader, AppleTvSession session)
    {
        if (session.NowPlaying is { } link)
        {
            var command = Enum.Parse<Command>(reader.GetTokenWire(AppleTvDeviceModel.CommandKey, NowPlayingCommands)!);
            return ct => link.SendAsync(command, ct);
        }

        var media = Enum.Parse<MediaControlCommand>(reader.GetTokenWire(AppleTvDeviceModel.CommandKey, CompanionCommands)!);
        return ct => session.Companion.ControlMediaAsync(media, ct);
    }

    private static Func<CancellationToken, Task> Seek(double position, AppleTvSession session)
    {
        var link = session.NowPlaying ?? throw new InvalidOperationException(AppleTvPlugin.NeedsAirPlay);
        return ct => link.SeekAsync(Math.Round(Math.Max(0, position)), ct);
    }

    private static Func<CancellationToken, Task> Volume(double percent, AppleTvSession session)
    {
        if (session.NowPlaying is { } link && link.Read().Volume is not null) return ct => link.SetVolumeAsync(percent, ct);
        if (session.Companion.Volume is not null) return ct => session.Companion.SetVolumeAsync(percent, ct);
        throw new InvalidOperationException(
            "The Apple TV cannot set a volume now. It can only while its sound output lets it, and not over HDMI-CEC or infrared.");
    }
}
