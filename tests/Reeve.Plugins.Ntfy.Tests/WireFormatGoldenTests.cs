using AwesomeAssertions;

namespace Reeve.Plugins.Ntfy.Tests;

public sealed class WireFormatGoldenTests
{
    [Theory]
    [InlineData("full")]
    [InlineData("minimal")]
    public async Task Publish_body_matches_the_golden_bytes(string shape)
    {
        var server = new FakeNtfyServer();
        NtfySettings.TryParse(Config.Valid(), out var settings, out _).Should().BeTrue();
        var message = shape == "full"
            ? new NtfyMessage("reeve_home", "Door \"<open>\" & ok – ü", "Café: water leak", 5, ["warning", "door"], "https://reeve.test/x?a=1&b=2")
            : new NtfyMessage("reeve_home", "hi");

        await NtfyPublisher.PublishAsync(new HttpClient(server), settings!, message, CancellationToken.None);

        server.Single.Body.Should().Be(shape == "full" ? FullGolden : MinimalGolden);
    }

    private const string FullGolden = @"{""topic"":""reeve_home"",""message"":""Door \""<open>\"" & ok – ü"",""title"":""Café: water leak"",""priority"":5,""tags"":[""warning"",""door""],""click"":""https://reeve.test/x?a=1&b=2""}";
    private const string MinimalGolden = @"{""topic"":""reeve_home"",""message"":""hi""}";
}
