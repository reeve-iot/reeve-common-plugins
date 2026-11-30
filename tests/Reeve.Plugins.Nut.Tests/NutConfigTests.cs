using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging;
using Reeve.PluginAbstractions;
using Reeve.PluginAuthoring.TestKit;

namespace Reeve.Plugins.Nut.Tests;

public class NutConfigTests
{
    [Fact]
    public void Parse_reads_all_fields()
    {
        var config = NutConfig.Parse(new Dictionary<string, string>
        {
            ["host"] = "nut.lan",
            ["port"] = "3500",
            ["upsName"] = "ups1",
            ["pollIntervalSeconds"] = "5",
            ["nominalPowerWatts"] = "900",
        });

        config.Should().Be(new NutConfig("nut.lan", 3500, "ups1", TimeSpan.FromSeconds(5), 900));
        config.SourceId.Should().Be("ups1@nut.lan:3500");
        config.LeaseResourceId.Should().Be("nut:nut.lan:3500/ups1");
    }

    [Fact]
    public void Parse_applies_defaults()
    {
        var config = NutConfig.Parse(new Dictionary<string, string> { ["host"] = "nut.lan", ["upsName"] = "ups1" });

        config.Port.Should().Be(3493);
        config.PollInterval.Should().Be(TimeSpan.FromSeconds(10));
        config.NominalPowerWatts.Should().BeNull();
    }

    [Fact]
    public void Parse_raises_poll_interval_to_floor_with_a_warning()
    {
        var logger = new RecordingLogger();
        var config = NutConfig.Parse(new Dictionary<string, string>
        {
            ["host"] = "nut.lan",
            ["upsName"] = "ups1",
            ["pollIntervalSeconds"] = "1",
        }, logger);

        config.PollInterval.Should().Be(TimeSpan.FromSeconds(NutConfig.MinPollSeconds));
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning)
            .Which.Message.Should().Contain("pollIntervalSeconds").And.Contain("1");
    }

    [Fact]
    public void Parse_does_not_warn_about_an_interval_at_or_above_the_floor()
    {
        var logger = new RecordingLogger();

        NutConfig.Parse(new Dictionary<string, string>
        {
            ["host"] = "nut.lan",
            ["upsName"] = "ups1",
            ["pollIntervalSeconds"] = NutConfig.MinPollSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }, logger);

        logger.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("nut.lan")]
    [InlineData("nut")]
    [InlineData("nut-server.home.arpa.")]
    [InlineData("nut_server")]
    [InlineData("ups-caf\u00e9.local")]
    [InlineData("ups-cafe\u0301.local")]
    [InlineData("192.168.1.10")]
    [InlineData("::1")]
    [InlineData("[::1]")]
    [InlineData("fe80::1%eth0")]
    [InlineData("[2001:db8::42]")]
    [InlineData("[::ffff:192.168.1.10]")]
    public void Parse_accepts_a_host_name_or_address_and_keeps_it_as_written(string host)
    {
        var config = NutConfig.Parse(new Dictionary<string, string> { ["host"] = host, ["upsName"] = "ups1" });

        config.Host.Should().Be(host);
        config.SourceId.Should().Be($"ups1@{host}:3493");
    }

    [Theory]
    [InlineData("192.168.001.005", "192.168.1.5")]
    [InlineData("10.0.0.01", "10.0.0.1")]
    [InlineData("127.000.000.001", "127.0.0.1")]
    [InlineData("0x7f.0.0.1", "127.0.0.1")]
    [InlineData("0xC0A80101", "192.168.1.1")]
    [InlineData("127.1", "127.0.0.1")]
    [InlineData("192.168.1", "192.168.0.1")]
    [InlineData("3232235777", "192.168.1.1")]
    [InlineData("[::1]:3493", "::1")]
    [InlineData("[::1]", "::1")]
    [InlineData("::1", "::1")]
    public void A_short_or_padded_literal_dials_the_address_dotnet_parses(string host, string dialled)
    {
        var released = IPAddress.Parse(host);

        var config = NutConfig.Parse(new Dictionary<string, string> { ["host"] = host, ["upsName"] = "ups1" });

        config.SourceId.Should().Be($"ups1@{host}:3493");
        IPAddress.Parse(config.ConnectHost).Should().Be(released);
        config.ConnectHost.Should().Be(dialled);
    }

    [Fact]
    public void A_name_is_dialled_as_written()
    {
        var config = NutConfig.Parse(new Dictionary<string, string> { ["host"] = "nut.lan", ["upsName"] = "ups1" });

        config.ConnectHost.Should().Be("nut.lan");
        config.Endpoint.Should().Be("nut.lan:3493");
    }

    [Fact]
    public void Endpoint_brackets_the_dialled_IPv6_address()
    {
        var config = NutConfig.Parse(new Dictionary<string, string> { ["host"] = "[::1]:3493", ["upsName"] = "ups1" });

        config.Endpoint.Should().Be("[::1]:3493");
    }

    [Theory]
    [InlineData("[::1]:3494", "3493", 1)]
    [InlineData("[::1]:3493", "3493", 0)]
    [InlineData("[::1]:3500", "3500", 0)]
    public void A_port_inside_the_host_is_ignored_with_a_warning_when_it_differs(string host, string port, int warnings)
    {
        var logger = new RecordingLogger();

        var config = NutConfig.Parse(
            new Dictionary<string, string> { ["host"] = host, ["port"] = port, ["upsName"] = "ups1" }, logger);

        config.Port.Should().Be(int.Parse(port, System.Globalization.CultureInfo.InvariantCulture));
        logger.Entries.Count(e => e.Level == LogLevel.Warning).Should().Be(warnings);
    }

    [Theory]
    [InlineData("127.1", "127.0.0.1")]
    [InlineData("10.1", "10.0.0.1")]
    [InlineData("3232235777", "192.168.1.1")]
    public void A_short_form_IPv4_address_is_accepted_with_a_warning_naming_the_dialled_address(string host, string dialled)
    {
        var logger = new RecordingLogger();

        var config = NutConfig.Parse(new Dictionary<string, string> { ["host"] = host, ["upsName"] = "ups1" }, logger);

        config.ConnectHost.Should().Be(dialled);
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Warning).Which.Message.Should().Contain(dialled);
    }

    [Fact]
    public void A_dotted_quad_is_accepted_without_a_warning()
    {
        var logger = new RecordingLogger();

        NutConfig.Parse(new Dictionary<string, string> { ["host"] = "192.168.001.005", ["upsName"] = "ups1" }, logger);

        logger.Entries.Should().BeEmpty();
    }

    [Theory]
    [InlineData("nut.lan:3493")]
    [InlineData("tcp://nut.lan")]
    [InlineData("nut lan")]
    [InlineData("nut..lan")]
    [InlineData("-nut.lan")]
    [InlineData("nut.lan/ups")]
    [InlineData("192.168.1.256")]
    [InlineData("1.2.3.09")]
    [InlineData("[::1")]
    [InlineData("::1]")]
    [InlineData("[[::1]]")]
    [InlineData("[192.168.1.10]")]
    [InlineData("1:2:3")]
    [InlineData("010.0.0.1")]
    [InlineData("0x7f.010.0.1")]
    [InlineData("192.168.001.010")]
    [InlineData("037777777777")]
    public void Parse_rejects_a_host_that_never_connected_or_was_misread(string host)
    {
        var act = () => NutConfig.Parse(new Dictionary<string, string> { ["host"] = host, ["upsName"] = "ups1" });

        act.Should().Throw<ArgumentException>().Which.Message.Should().Contain("host");
    }

    [Fact]
    public void Parse_ignores_key_case()
    {
        var config = NutConfig.Parse(new Dictionary<string, string> { ["HOST"] = "nut.lan", ["UpsName"] = "ups1" });

        config.SourceId.Should().Be("ups1@nut.lan:3493");
    }

    [Theory]
    [InlineData("host", null, "host")]
    [InlineData("host", "  ", "host")]
    [InlineData("upsName", null, "upsName")]
    [InlineData("port", "0", "port")]
    [InlineData("port", "65536", "port")]
    [InlineData("port", "abc", "port")]
    [InlineData("nominalPowerWatts", "0", "nominalPowerWatts")]
    [InlineData("nominalPowerWatts", "-5", "nominalPowerWatts")]
    [InlineData("nominalPowerWatts", "x", "nominalPowerWatts")]
    [InlineData("pollIntervalSeconds", "x", "pollIntervalSeconds")]
    [InlineData("upsName", "ups 1", "upsName")]
    [InlineData("upsName", "ups\"1", "upsName")]
    [InlineData("upsName", "ups\\1", "upsName")]
    [InlineData("upsName", "ups\n1", "upsName")]
    [InlineData("upsName", "ups\t1", "upsName")]
    [InlineData("upsName", "ups\u00fc", "upsName")]
    public void Parse_rejects_an_invalid_field_naming_it(string key, string? value, string expectedInMessage)
    {
        var config = new Dictionary<string, string> { ["host"] = "nut.lan", ["upsName"] = "ups1" };
        if (value is null)
        {
            config.Remove(key);
        }
        else
        {
            config[key] = value;
        }

        var act = () => NutConfig.Parse(config);

        act.Should().Throw<ArgumentException>().Which.Message.Should().Contain(expectedInMessage);
    }

    [Fact]
    public async Task Plugin_with_invalid_config_reports_NotConfigured_and_starts_without_throwing()
    {
        using var host = new FakePluginHostServices();
        var plugin = new NutPlugin(Guid.NewGuid(), new Dictionary<string, string> { ["host"] = "nut.lan" }, host);

        var act = async () => await plugin.StartAsync(CancellationToken.None);
        await act.Should().NotThrowAsync();

        var health = plugin.GetHealth();
        health.Status.Should().Be(PluginHealthStatus.NotConfigured);
        health.Message.Should().Contain("upsName");
    }
}
