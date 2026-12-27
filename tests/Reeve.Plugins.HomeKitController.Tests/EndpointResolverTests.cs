using AwesomeAssertions;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Tests;

public sealed class EndpointResolverTests
{
    private const string PairedId = "AA:BB:CC:DD:EE:FF";
    private const string OtherId = "11:11:11:11:11:11";
    private const string Address = "192.0.2.40";

    private sealed class HeardOnTheNetwork(params HapAdvertisement[] advertisements) : IHapBrowser
    {
        public int Scans { get; private set; }

        public Task<IReadOnlyList<HapAdvertisement>> BrowseAsync(CancellationToken cancellationToken)
        {
            Scans++;
            return Task.FromResult<IReadOnlyList<HapAdvertisement>>(advertisements);
        }
    }

    private static Task<HapEndpoint> ResolveAsync(string? pairingId, params HapAdvertisement[] heard) => ResolveAtAsync(Address, pairingId, heard);

    private static Task<HapEndpoint> ResolveAtAsync(string host, string? pairingId, params HapAdvertisement[] heard) =>
        new MdnsHapEndpointResolver(new HeardOnTheNetwork(heard))
            .ResolveAsync(new HomeKitConfig(host, null, TimeSpan.FromSeconds(60)), pairingId, TestContext.Current.CancellationToken);

    [Fact]
    public async Task A_configured_port_is_used_without_asking_the_network()
    {
        var network = new HeardOnTheNetwork();

        var endpoint = await new MdnsHapEndpointResolver(network)
            .ResolveAsync(new HomeKitConfig(Address, 51826, TimeSpan.FromSeconds(60)), null, TestContext.Current.CancellationToken);

        endpoint.Should().Be(new HapEndpoint(Address, 51826));
        network.Scans.Should().Be(0);
    }

    [Fact]
    public async Task Before_pairing_the_accessory_is_the_one_advertised_at_the_configured_address()
    {
        var endpoint = await ResolveAtAsync("2001:db8::41", null,
            new HapAdvertisement([Address], 40001, OtherId),
            new HapAdvertisement(["192.0.2.41", "2001:db8::41"], 40002, PairedId, HasAuthenticationCoprocessor: true));

        endpoint.Should().Be(new HapEndpoint("2001:db8::41", 40002, HasAuthenticationCoprocessor: true, PairedId));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(PairedId)]
    public async Task An_accessory_heard_on_several_interfaces_is_still_one_accessory(string? pairingId)
    {
        var endpoint = await ResolveAsync(pairingId,
            new HapAdvertisement([Address], 40001, PairedId),
            new HapAdvertisement([Address, "2001:db8::40"], 40001, "aa:bb:cc:dd:ee:ff"),
            new HapAdvertisement([Address], 40001, PairedId));

        endpoint.Port.Should().Be(40001);
    }

    [Fact]
    public async Task Two_accessories_at_one_address_are_refused_with_the_ports_to_choose_from()
    {
        var act = () => ResolveAsync(null, new HapAdvertisement([Address], 40002, PairedId), new HapAdvertisement([Address], 40001, OtherId));

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*40001, 40002*Port field*");
    }

    [Fact]
    public async Task After_pairing_the_identifier_tells_the_accessories_at_one_address_apart()
    {
        var endpoint = await ResolveAsync(PairedId,
            new HapAdvertisement([Address], 40001, OtherId), new HapAdvertisement([Address], 40002, "aa:bb:cc:dd:ee:ff"));

        endpoint.Port.Should().Be(40002);
    }

    [Fact]
    public async Task A_paired_accessory_that_moved_is_reported_with_its_new_address()
    {
        var act = () => ResolveAsync(PairedId, new HapAdvertisement([Address], 40001, OtherId), new HapAdvertisement(["192.0.2.99"], 40009, PairedId));

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*192.0.2.99*Change the accessory address*");
    }

    [Fact]
    public async Task Silence_is_reported_with_what_to_do()
    {
        var act = () => ResolveAsync(null, new HapAdvertisement(["192.0.2.41"], 40001, OtherId));

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("No HomeKit accessory at 192.0.2.40*Port field*");
    }
}
