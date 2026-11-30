using System.Linq;
using AwesomeAssertions;
using Reeve.Plugins.ESPHome;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeStaticHostsTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n , ; \n")]
    public void Empty_or_blank_yields_no_hosts(string? raw)
    {
        ESPHomePlugin.ParseStaticHosts(raw).Should().BeEmpty();
    }

    [Fact]
    public void Host_without_port_defaults_to_6053()
    {
        var hosts = ESPHomePlugin.ParseStaticHosts("192.0.2.70");
        hosts.Should().ContainSingle();
        hosts[0].Host.Should().Be("192.0.2.70");
        hosts[0].Port.Should().Be(6053);
        hosts[0].NodeId.Should().Be("192.0.2.70");
    }

    [Fact]
    public void Host_with_port_is_parsed()
    {
        var hosts = ESPHomePlugin.ParseStaticHosts("esphome-proxy.local:6054");
        hosts.Should().ContainSingle();
        hosts[0].Host.Should().Be("esphome-proxy.local");
        hosts[0].Port.Should().Be(6054);
    }

    [Fact]
    public void Multiple_entries_across_newlines_and_commas_are_split_and_deduped()
    {
        var hosts = ESPHomePlugin.ParseStaticHosts("192.0.2.70:6053\n10.0.0.5 , 192.0.2.70 ; host2:1234");
        hosts.Select(h => h.Host).Should().Equal("192.0.2.70", "10.0.0.5", "host2");
        hosts.Single(h => h.Host == "host2").Port.Should().Be(1234);
        hosts.Count(h => h.Host == "192.0.2.70").Should().Be(1);
    }

    [Theory]
    [InlineData("host:0")]
    [InlineData("host:70000")]
    [InlineData("host:notaport")]
    public void Invalid_port_falls_back_to_treating_whole_entry_as_host(string raw)
    {
        var hosts = ESPHomePlugin.ParseStaticHosts(raw);
        hosts.Should().ContainSingle();
        hosts[0].Host.Should().Be(raw);
        hosts[0].Port.Should().Be(6053);
    }

    [Fact]
    public void Bracketed_ipv6_with_port_is_parsed()
    {
        var hosts = ESPHomePlugin.ParseStaticHosts("[fe80::1]:6053");
        hosts.Should().ContainSingle();
        hosts[0].Host.Should().Be("fe80::1");
        hosts[0].Port.Should().Be(6053);
    }

    [Fact]
    public void Bare_ipv6_without_brackets_is_treated_as_host_verbatim()
    {
        var hosts = ESPHomePlugin.ParseStaticHosts("fe80::1");
        hosts.Should().ContainSingle();
        hosts[0].Host.Should().Be("fe80::1");
        hosts[0].Port.Should().Be(6053);
    }
}
