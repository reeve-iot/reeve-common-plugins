using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Discovery;
using Reeve.Plugins.Onvif.Discovery;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class DiscoveryTests
{
    private static string Match(string relatesTo, string address, string types = "tds:Device x:NetworkVideoTransmitter", string identity = "urn:uuid:1") => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <env:Envelope xmlns:env="http://www.w3.org/2003/05/soap-envelope" xmlns:wa="http://schemas.xmlsoap.org/ws/2004/08/addressing"
          xmlns:wd="http://schemas.xmlsoap.org/ws/2005/04/discovery" xmlns:x="http://www.onvif.org/ver10/network/wsdl" xmlns:tds="http://www.onvif.org/ver10/device/wsdl">
        <env:Header><wa:RelatesTo>{relatesTo}</wa:RelatesTo></env:Header><env:Body><wd:ProbeMatches><wd:ProbeMatch>
        <wa:EndpointReference><wa:Address>{identity}</wa:Address></wa:EndpointReference><wd:Types>{types}</wd:Types>
        <wd:Scopes>onvif://www.onvif.org/type/video_encoder onvif://www.onvif.org/name/Front%20door onvif://www.onvif.org/hardware/D4</wd:Scopes>
        <wd:XAddrs>http://[fe80::1]/onvif/device_service {address}</wd:XAddrs><wd:MetadataVersion>1</wd:MetadataVersion>
        </wd:ProbeMatch></wd:ProbeMatches></env:Body></env:Envelope>
        """;

    [Fact]
    public async Task A_camera_that_answers_the_probe_is_offered_with_its_address_filled_in()
    {
        using var camera = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var finder = new WsDiscovery
        {
            Target = (IPEndPoint)camera.Client.LocalEndPoint!,
            Interfaces = () => [IPAddress.Loopback],
            Window = TimeSpan.FromSeconds(1),
        };
        var answering = Task.Run(async () =>
        {
            var probe = await camera.ReceiveAsync();
            var envelope = XElement.Parse(Encoding.UTF8.GetString(probe.Buffer));
            var id = envelope.Descendants().Single(e => e.Name.LocalName == "MessageID").Value;
            await camera.SendAsync(Encoding.UTF8.GetBytes(Match("urn:uuid:other", "http://127.0.0.1/", identity: "urn:uuid:9")), probe.RemoteEndPoint);
            await camera.SendAsync(Encoding.UTF8.GetBytes("not xml"), probe.RemoteEndPoint);
            await camera.SendAsync(Encoding.UTF8.GetBytes(Match(id, "http://127.0.0.1:2020/onvif/device_service")), probe.RemoteEndPoint);
            await camera.SendAsync(Encoding.UTF8.GetBytes(Match(id, "http://127.0.0.1:2020/onvif/device_service")), probe.RemoteEndPoint);
            return envelope;
        });
        await using var plugin = new OnvifPlugin(Guid.NewGuid(), new Dictionary<string, string>(), new TestHost()) { Finder = finder };

        var found = await ((IDiscoveryProvider)plugin).DiscoverAsync(CancellationToken.None);

        var probed = await answering;
        probed.Descendants().Single(e => e.Name.LocalName == "Types").Value.Should().EndWith(":NetworkVideoTransmitter");
        var candidate = found.Should().ContainSingle().Subject;
        candidate.SuggestedPluginTypeId.Should().Be(new OnvifPluginFactory().PluginTypeId);
        candidate.Identifier.Should().NotContain("uuid");
        (candidate.Metadata["name"], candidate.Metadata["product"]).Should().Be(("Front door", "D4"));
        Prefilled(candidate).Should().BeEquivalentTo(new Dictionary<string, string> { ["Host"] = "127.0.0.1", ["Port"] = "2020" });
    }

    private static Dictionary<string, string> Prefilled(DiscoveredCandidate candidate)
    {
        const string prefix = "$candidate.metadata.";
        var matcher = ((IPluginFactory)new OnvifPluginFactory()).DiscoveryMatchers.Should().ContainSingle().Subject;
        matcher.Criteria.Should().OnlyContain(c => Equals(candidate.Metadata[c.Key], c.Value));
        return matcher.Prefill!.ToDictionary(p => p.Key, p => $"{candidate.Metadata[p.Value[prefix.Length..]]}");
    }

    [Theory]
    [InlineData("http://198.51.100.9/onvif/device_service", "dn:NetworkVideoTransmitter")]
    [InlineData("ftp://192.0.2.7/x", "dn:NetworkVideoTransmitter")]
    [InlineData("http://192.0.2.7/x", "dn:Printer")]
    public void An_answer_that_names_another_host_or_is_no_camera_is_ignored(string address, string types) =>
        WsDiscovery.Read(Match("urn:uuid:p", address, types), "urn:uuid:p", IPAddress.Parse("192.0.2.7")).Should().BeEmpty();

    [Fact]
    public async Task The_camera_of_the_instance_itself_is_not_offered()
    {
        using var camera = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var finder = new WsDiscovery
        {
            Target = (IPEndPoint)camera.Client.LocalEndPoint!,
            Interfaces = () => [IPAddress.Loopback],
            Window = TimeSpan.FromMilliseconds(600),
        };
        var answering = Task.Run(async () =>
        {
            var probe = await camera.ReceiveAsync();
            var id = XElement.Parse(Encoding.UTF8.GetString(probe.Buffer)).Descendants().Single(e => e.Name.LocalName == "MessageID").Value;
            await camera.SendAsync(Encoding.UTF8.GetBytes(Match(id, "http://127.0.0.1/onvif/device_service")), probe.RemoteEndPoint);
        });

        (await finder.FindAsync("127.0.0.1", CancellationToken.None)).Should().BeEmpty();
        await answering;
    }
}
