using System.Text;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.MideaAc.Credentials;
using Xunit;

namespace Reeve.Plugins.MideaAc.Tests;

public sealed class WireFormatGoldenTests
{
    [Fact]
    public async Task Stored_credentials_match_the_golden_bytes_and_load_back()
    {
        var storage = Substitute.For<IObjectStorage>();
        byte[]? written = null;
        storage.PutBytesAsync(Arg.Any<string>(), Arg.Do<ReadOnlyMemory<byte>>(b => written = b.ToArray()), Arg.Any<PutOptions?>(), Arg.Any<CancellationToken>())
            .Returns(Task.CompletedTask);
        var store = new MideaCredentialStore(storage, NullLogger.Instance);

        await store.SaveAsync(new MideaCredentials { DeviceId = 42, Token = "t<o>k", Key = "k\"y", Origin = MideaCredentialOrigin.Cloud }, default);

        Encoding.UTF8.GetString(written!).Should().Be(CredentialsGolden);
        storage.GetBytesAsync("credentials/42", Arg.Any<CancellationToken>()).Returns(Encoding.UTF8.GetBytes(CredentialsGolden));
        var loaded = await store.TryLoadAsync(42, default);
        loaded!.Token.Should().Be("t<o>k");
        loaded.Key.Should().Be("k\"y");
    }

    private const string CredentialsGolden = @"{""Token"":""t\u003Co\u003Ek"",""Key"":""k\u0022y""}";
}
