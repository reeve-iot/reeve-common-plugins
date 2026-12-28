using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.Contracts.Devices.Canonical;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.Plugins.Cast;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class WireFormatGoldenTests
{
    private static readonly CastAppCatalog Apps = new(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["YouTube"] = "233637DE",
    });

    public static TheoryData<string, DeviceCommandValue> Commands => new()
    {
        { "pause", DeviceCommandValue.Enum("mediaplayer.command", "pause") },
        { "volume", DeviceCommandValue.Number("mediaplayer.volume", 33) },
        { "mute", DeviceCommandValue.Toggle("mediaplayer.isMuted", true) },
        { "seek", DeviceCommandValue.Number("mediaplayer.position", 12.5) },
        { "launch", DeviceCommandValue.OpenEnum("mediaplayer.source", "YouTube") },
    };

    [Theory]
    [MemberData(nameof(Commands))]
    public void Command_json_matches_the_golden_bytes(string name, DeviceCommandValue value)
    {
        var wire = CastCommandTranslator.Translate(DeviceCommand.Single(DeviceType.MediaPlayer, value), Apps, mediaSessionId: 3, requestId: 7);

        wire.Json.Should().Be(CommandGolden[name]);
    }

    [Fact]
    public async Task Raw_combined_state_matches_the_golden_bytes()
    {
        await using var receiver = new MockCastReceiver();
        receiver.Start();
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IPluginConnectionOwnership>().Returns((IPluginConnectionOwnership?)null);
        host.Logger.Returns(NullLogger.Instance);
        var events = Substitute.For<IDeviceEventSink>();
        host.DeviceEvents.Returns(events);
        var plugin = new CastPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, host) { DeviceAuthenticator = CastTestPki.Default.Authenticator() };
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync("cast-uuid", "127.0.0.1", receiver.Port, "Living Room TV");
        var until = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(8);
        while (!RawStates(events).Contains(RawWithMedia) && DateTimeOffset.UtcNow < until)
            await Task.Delay(50);
        await plugin.StopAsync(default);

        RawStates(events).Should().Contain(RawWithMedia).And.OnlyContain(raw => raw == RawWithMedia || raw == RawReceiverOnly);
    }

    private static List<string> RawStates(IDeviceEventSink events) => events.ReceivedCalls()
        .Where(c => c.GetMethodInfo().Name == nameof(IDeviceEventSink.DeviceStateChangedAsync))
        .Select(c => c.GetArguments().OfType<string>().Last())
        .ToList();

    private static readonly IReadOnlyDictionary<string, string> CommandGolden = new Dictionary<string, string>
    {
        ["pause"] = @"{""type"":""PAUSE"",""mediaSessionId"":3,""requestId"":7}",
        ["volume"] = @"{""type"":""SET_VOLUME"",""requestId"":7,""volume"":{""level"":0.33}}",
        ["mute"] = @"{""type"":""SET_VOLUME"",""requestId"":7,""volume"":{""muted"":true}}",
        ["seek"] = @"{""type"":""SEEK"",""currentTime"":12.5,""mediaSessionId"":3,""requestId"":7}",
        ["launch"] = @"{""type"":""LAUNCH"",""appId"":""233637DE"",""requestId"":7}",
    };

    private const string RawReceiverOnly = @"{""receiver"":{""type"":""RECEIVER_STATUS"",""status"":{""applications"":[{""appId"":""233637DE"",""displayName"":""YouTube"",""sessionId"":""session-1"",""transportId"":""web-1"",""statusText"":""YouTube""}],""volume"":{""level"":0.5,""muted"":false}}},""media"":null}";
    private const string RawWithMedia = @"{""receiver"":{""type"":""RECEIVER_STATUS"",""status"":{""applications"":[{""appId"":""233637DE"",""displayName"":""YouTube"",""sessionId"":""session-1"",""transportId"":""web-1"",""statusText"":""YouTube""}],""volume"":{""level"":0.5,""muted"":false}}},""media"":{""type"":""MEDIA_STATUS"",""status"":[{""mediaSessionId"":1,""playerState"":""PLAYING"",""currentTime"":10,""media"":{""duration"":200,""metadata"":{""title"":""T"",""artist"":""A""}}}]}}";
}
