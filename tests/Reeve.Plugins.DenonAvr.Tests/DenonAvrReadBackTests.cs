using AwesomeAssertions;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.DLNA.Tests;
using Xunit;

namespace Reeve.Plugins.DenonAvr.Tests;

public sealed class DenonAvrReadBackTests
{
    private static readonly DeviceCommandValue PowerOn = DeviceCommandValue.Toggle("mediaplayer.isOn", true);
    private static readonly DeviceCommandValue PowerOff = DeviceCommandValue.Toggle("mediaplayer.isOn", false);
    private static readonly DeviceCommandValue Mute = DeviceCommandValue.Toggle("mediaplayer.isMuted", true);

    private static DeviceCommandValue Volume(double percent) => DeviceCommandValue.Number("mediaplayer.volume", percent);

    private static DeviceCommandValue Source(string name) => DeviceCommandValue.OpenEnum("mediaplayer.source", name);

    private static async Task SendAsync(ScriptedReceiver receiver, string zone, params DeviceCommandValue[] values)
    {
        var (plugin, _) = await TestHost.StartAsync(receiver, ("Zone2", "true"));
        await using var _1 = plugin;
        receiver.ForgetRequests();
        await plugin.SendDeviceCommandAsync(zone, new DeviceCommand(DeviceType.MediaPlayer, values), default);
    }

    public static TheoryData<string, bool, string, string> IgnoredCommands => new()
    {
        { "main", true, "power", "standby" },
        { "main", false, "source", "Projector" },
        { "main", false, "volume", "45" },
        { "main", false, "mute", "off" },
        { "zone2", false, "source", "CD" },
        { "zone2", false, "volume", "30" },
    };

    [Theory]
    [MemberData(nameof(IgnoredCommands))]
    public async Task A_command_the_receiver_ignores_is_sent_but_not_confirmed(string zone, bool standby, string value, string reported)
    {
        var receiver = new ScriptedReceiver { On = !standby, Zone2On = true, Ignores = _ => true };
        var command = value switch
        {
            "power" => PowerOn,
            "source" => Source("HEOS Music"),
            "volume" => Volume(60),
            _ => Mute,
        };

        var act = () => SendAsync(receiver, zone, command);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage($"*sent but not confirmed*still reports*{value} '{reported}'*");
    }

    [Theory]
    [InlineData("main")]
    [InlineData("zone2")]
    public async Task Every_value_the_receiver_takes_is_confirmed(string zone)
    {
        var receiver = new ScriptedReceiver { On = false };

        var act = () => SendAsync(receiver, zone, PowerOn, Source("HEOS Music"), Volume(60.5), Mute);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_volume_the_receiver_limits_fails_and_names_what_it_reports()
    {
        var receiver = new ScriptedReceiver();
        receiver.Intercept = (request, _) =>
        {
            if (request.PathAndQuery.Contains("Volume.xml", StringComparison.Ordinal)) receiver.Volume = "-10.0";
            return Task.FromResult<HttpResponseMessage?>(null);
        };
        receiver.Ignores = _ => true;

        var act = () => SendAsync(receiver, "main", Volume(90));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*reports the volume '70' instead of '90'*");
    }

    [Fact]
    public async Task A_volume_a_zone_rounds_to_a_whole_decibel_is_confirmed()
    {
        var receiver = new ScriptedReceiver { Zone2On = true, Ignores = _ => true };
        receiver.Intercept = (request, _) =>
        {
            if (request.PathAndQuery.Contains("Volume.xml", StringComparison.Ordinal)) receiver.Zone2Volume = "-20";
            return Task.FromResult<HttpResponseMessage?>(null);
        };

        var act = () => SendAsync(receiver, "zone2", Volume(59.5));

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_network_source_is_confirmed_by_any_network_source()
    {
        var receiver = new ScriptedReceiver { Ignores = _ => true };
        receiver.Intercept = (request, _) =>
        {
            if (request.PathAndQuery.EndsWith("SINET", StringComparison.Ordinal)) receiver.Source = "Internet Radio";
            return Task.FromResult<HttpResponseMessage?>(null);
        };

        var act = () => SendAsync(receiver, "main", Source("HEOS Music"));

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_value_the_receiver_does_not_report_is_not_checked()
    {
        var act = () => SendAsync(new ScriptedReceiver { Muted = null, Ignores = _ => true }, "main", Mute);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task A_status_that_cannot_be_read_leaves_the_command_unconfirmed()
    {
        var receiver = new ScriptedReceiver();
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        receiver.Intercept = (request, _) => ScriptedReceiver.IsReadBack(request)
            ? throw new HttpRequestException("broken")
            : Task.FromResult<HttpResponseMessage?>(null);

        var act = () => plugin.SendDeviceCommandAsync("main", TestHost.Command(Volume(60)), default);

        await act.Should().ThrowAsync<TimeoutException>().WithMessage("*could not be read*sent but not confirmed*");
    }

    [Theory]
    [InlineData("main", "main zone")]
    [InlineData("zone2", "Zone 2")]
    public async Task A_command_to_a_zone_in_standby_is_not_sent_and_says_so(string zone, string named)
    {
        var receiver = new ScriptedReceiver { On = false };

        var act = () => SendAsync(receiver, zone, Volume(60));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage($"*{named}*standby*not sent*");
        receiver.Requests.Should().NotContain(r => r.PathAndQuery.Contains("formiPhoneApp"));
    }

    [Fact]
    public async Task A_zone_switched_on_since_the_last_reading_takes_the_command()
    {
        var receiver = new ScriptedReceiver { On = false };
        var (plugin, _) = await TestHost.StartAsync(receiver);
        await using var _1 = plugin;
        receiver.On = true;

        await plugin.SendDeviceCommandAsync("main", TestHost.Command(Volume(60)), default);

        receiver.Volume.Should().Be("-20.0");
    }

    [Fact]
    public async Task Switching_a_zone_off_is_confirmed_and_its_other_values_are_not_checked()
    {
        var receiver = new ScriptedReceiver { Ignores = path => !path.Contains("Power.xml", StringComparison.Ordinal) };

        var act = () => SendAsync(receiver, "main", PowerOff, Volume(60));

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task Dragging_the_volume_confirms_every_step_with_a_few_shared_reads()
    {
        var clock = new ManualTimeProvider();
        var receiver = new ScriptedReceiver();
        var (plugin, _) = await TestHost.StartTimedAsync(receiver, clock);
        await using var _1 = plugin;
        receiver.ForgetRequests();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var letThrough = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        receiver.Intercept = async (request, ct) =>
        {
            if (!ScriptedReceiver.IsReadBack(request)) return null;
            reached.TrySetResult();
            await letThrough.Task.WaitAsync(ct);
            return null;
        };
        var steps = new List<Task> { plugin.SendDeviceCommandAsync("main", TestHost.Command(Volume(50)), default) };
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30));

        for (var volume = 51; volume <= 70; volume++)
        {
            var sent = receiver.NextRequestAsync(r => r.PathAndQuery.Contains("Volume.xml", StringComparison.Ordinal));
            steps.Add(plugin.SendDeviceCommandAsync("main", TestHost.Command(Volume(volume)), default));
            await sent;
        }

        letThrough.SetResult();
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + TimeSpan.FromMilliseconds(500));
        clock.Advance(TimeSpan.FromMilliseconds(500));
        await Task.WhenAll(steps).WaitAsync(TimeSpan.FromSeconds(30));

        receiver.ReadBacks.Should().Be(2);
        receiver.Volume.Should().Be("-10.0");
    }

    [Fact]
    public async Task A_receiver_that_reports_the_value_a_moment_later_is_waited_for()
    {
        var clock = new ManualTimeProvider();
        var receiver = new ScriptedReceiver { Ignores = _ => true };
        var (plugin, _) = await TestHost.StartTimedAsync(receiver, clock);
        await using var _1 = plugin;
        var step = TimeSpan.FromMilliseconds(500);
        var send = plugin.SendDeviceCommandAsync("main", TestHost.Command(Volume(60)), default);
        await clock.WhenArmedAtAsync(clock.GetUtcNow() + step);
        send.IsCompleted.Should().BeFalse();

        receiver.Volume = "-20.0";
        clock.Advance(step);

        await send.WaitAsync(TimeSpan.FromSeconds(30));
    }
}
