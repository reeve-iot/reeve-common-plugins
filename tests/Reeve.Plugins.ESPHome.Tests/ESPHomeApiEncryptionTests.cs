using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.PluginAbstractions.ObjectStorage;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeApiEncryptionTests
{
    private const string Node = "a4cf12ab34cd";
    private static readonly TimeSpan ShortWait = TimeSpan.FromSeconds(10);

    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);
    private readonly InMemoryObjectStorage storage = new();
    private readonly IPluginHostServices host;
    private readonly ESPHomePlugin plugin;

    public ESPHomeApiEncryptionTests()
    {
        host = Substitute.For<IPluginHostServices>();
        host.Logger.Returns(NullLogger.Instance);
        host.AuditSink.Returns(Substitute.For<IPluginAuditSink>());
        var access = Substitute.For<IObjectStorageAccess>();
        access.Storage.Returns(storage);
        host.TryGet<IObjectStorageAccess>().Returns(access);
        plugin = new ESPHomePlugin(Guid.NewGuid(), new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, host);
    }

    [Fact]
    public async Task An_encrypted_node_with_its_key_runs_the_whole_api_session_encrypted()
    {
        await using var server = new MockESPHomeServer(noisePsk: key);
        server.Start();
        await plugin.StartAsync(default);
        await SetKeyAsync(Convert.ToBase64String(key));

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        server.PlaintextAttempts.Should().Be(0);
        server.HandshakesCompleted.Should().Be(1);
        (await ObservedAsync()).Should().Contain("Connected (encrypted)");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Healthy);
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_node_advertising_encryption_without_a_key_is_never_dialled_until_a_key_is_set()
    {
        await using var server = new MockESPHomeServer(noisePsk: key);
        server.Start();
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null, apiEncryptionAdvertised: true, advertisedName: "living-room");
        await TestWaits.WaitUntilAsync(async () => (await ObservedAsync()).Contains("Encryption key required"), "the key-required status");
        (await ObservedAsync()).Should().Contain("living-room", "the advertised name identifies a node that never got far enough to name itself");
        plugin.GetHealth().Message.Should().Contain("EncryptionKeyRequired: 1");

        await Task.Delay(TimeSpan.FromSeconds(3.5));
        server.ConnectionsAccepted.Should().Be(0, "a node known to require encryption gets no plaintext hello");

        await SetKeyAsync(Convert.ToBase64String(key));
        await TestWaits.WaitForHandshakeAsync(server, TimeSpan.FromSeconds(2.5));
        server.PlaintextAttempts.Should().Be(0);
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_node_that_answers_plaintext_with_the_encryption_preamble_waits_for_a_key_without_redialling()
    {
        await using var server = new MockESPHomeServer(noisePsk: key);
        server.Start();
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(async () => (await ObservedAsync()).Contains("Encryption key required"), "the key-required status");
        await Task.Delay(TimeSpan.FromSeconds(3));

        server.PlaintextAttempts.Should().Be(1, "once the node asked for encryption it never gets plaintext again");
        server.ConnectionsAccepted.Should().Be(1);

        await SetKeyAsync(Convert.ToBase64String(key));
        await TestWaits.WaitForHandshakeAsync(server, ShortWait);
        server.PlaintextAttempts.Should().Be(1);
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_wrong_key_is_reported_as_rejected_backs_off_and_never_falls_back_to_plaintext()
    {
        await using var server = new MockESPHomeServer(noisePsk: key);
        server.Start();
        await plugin.StartAsync(default);
        await SetKeyAsync(Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(async () => (await ObservedAsync()).Contains("Encryption key rejected"), "the key-rejected status");
        await TestWaits.WaitUntilAsync(() => server.HandshakesRejected >= 3, "the third rejected handshake", ShortWait);

        var rejected = server.RejectionTimestamps;
        System.Diagnostics.Stopwatch.GetElapsedTime(rejected[0], rejected[1]).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(0.9), "the first rejection waits 1 s");
        System.Diagnostics.Stopwatch.GetElapsedTime(rejected[1], rejected[2]).Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1.9), "each rejected handshake doubles the wait");
        server.PlaintextAttempts.Should().Be(0);
        plugin.GetHealth().Message.Should().Contain("EncryptionKeyRejected: 1");

        await SetKeyAsync(Convert.ToBase64String(key));
        await TestWaits.WaitForHandshakeAsync(server, ShortWait);
        server.PlaintextAttempts.Should().Be(0);
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_key_for_a_plaintext_node_is_reported_and_no_plaintext_is_sent()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        await plugin.StartAsync(default);
        await SetKeyAsync(Convert.ToBase64String(key));

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(async () => (await ObservedAsync()).Contains("Encryption not enabled on node"), "the not-enabled status");

        server.PlaintextAttempts.Should().Be(0);
        server.ReceivedMessages.Should().BeEmpty();
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_plaintext_node_without_a_key_connects_in_plaintext()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        server.EncryptedAttempts.Should().Be(0);
        (await ObservedAsync()).Should().Contain("| Connected |");
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task The_key_is_never_echoed_and_the_keys_view_lists_only_node_ids()
    {
        var encoded = Convert.ToBase64String(key);
        var finish = (ConfigFlowResult.Finish)await SetKeyAsync(encoded);

        string.Join("|", finish.FinalConfig.Values.Select(v => v?.ToString())).Should().NotContain(encoded);
        var view = (await plugin.BuildViewAsync("api-keys", default))!.Payload;
        view.Should().Contain(Node).And.NotContain(encoded);
        (await storage.GetBytesAsync("api-key/" + Node)).Should().Equal(key);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not base64!")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==")]
    public async Task A_key_that_is_not_32_bytes_of_base64_is_refused(string candidate)
    {
        var result = await SetKeyAsync(candidate);

        result.Should().BeOfType<ConfigFlowResult.Retry>();
        storage.ListKeysAsync("api-key/").ToBlockingEnumerable().Should().BeEmpty();
    }

    [Fact]
    public async Task Removing_the_key_of_a_node_that_requires_encryption_stops_it_connecting()
    {
        await using var server = new MockESPHomeServer(noisePsk: key);
        server.Start();
        await plugin.StartAsync(default);
        await SetKeyAsync(Convert.ToBase64String(key));
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null, apiEncryptionAdvertised: true);
        await TestWaits.WaitForHandshakeAsync(server);

        await RemoveKeyAsync();

        await TestWaits.WaitUntilAsync(async () => (await ObservedAsync()).Contains("Encryption key required"), "the key-required status");
        server.PlaintextAttempts.Should().Be(0);
        await plugin.StopAsync(default);
    }

    [Theory]
    [InlineData("api_encryption", "Noise_NNpsk0_25519_ChaChaPoly_SHA256", true)]
    [InlineData("API_ENCRYPTION", "Noise_NNpsk0_25519_ChaChaPoly_SHA256", true)]
    [InlineData("api_encryption", "", false)]
    [InlineData("api_encryption_supported", "Noise_NNpsk0_25519_ChaChaPoly_SHA256", false)]
    public void Only_a_non_empty_api_encryption_record_marks_a_node_as_encrypted(string txtKey, string txtValue, bool expected)
    {
        var txt = new Dictionary<string, string> { ["mac"] = Node, [txtKey] = txtValue };

        ESPHomeDiscoveryService.AdvertisesApiEncryption(txt).Should().Be(expected);
    }

    [Fact]
    public async Task A_key_store_that_cannot_be_read_refuses_to_dial_instead_of_falling_back_to_plaintext()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        storage.FailReads = true;
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(async () => (await ObservedAsync()).Contains("Encryption key unavailable"), "the key-unavailable status");
        await Task.Delay(TimeSpan.FromSeconds(1.5));

        server.ConnectionsAccepted.Should().Be(0, "a key that could not be read is not the same as no key");
        plugin.GetHealth().Message.Should().Contain("EncryptionKeyUnavailable: 1");

        storage.FailReads = false;
        await TestWaits.WaitForHandshakeAsync(server, ShortWait);
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_stored_key_of_the_wrong_length_refuses_to_dial()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        await storage.PutBytesAsync("api-key/" + Node, new byte[16]);
        await plugin.StartAsync(default);

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(async () => (await ObservedAsync()).Contains("Encryption key unavailable"), "the key-unavailable status");
        await Task.Delay(TimeSpan.FromSeconds(1.5));

        server.ConnectionsAccepted.Should().Be(0);
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_key_read_before_keeps_the_node_encrypted_while_the_store_is_unreadable()
    {
        await using var server = new MockESPHomeServer(noisePsk: key);
        server.Start();
        await plugin.StartAsync(default);
        await SetKeyAsync(Convert.ToBase64String(key));
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        storage.FailReads = true;
        server.DropConnections();

        await TestWaits.WaitUntilAsync(() => server.HandshakesCompleted >= 2, "the reconnect with the key read before", ShortWait);
        server.PlaintextAttempts.Should().Be(0);
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Removing_the_key_of_a_reflashed_plaintext_node_brings_it_back_without_a_restart()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        await plugin.StartAsync(default);
        await SetKeyAsync(Convert.ToBase64String(key));

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null, apiEncryptionAdvertised: true);
        await TestWaits.WaitUntilAsync(async () => (await ObservedAsync()).Contains("Encryption not enabled on node"), "the not-enabled status");
        server.PlaintextAttempts.Should().Be(0);

        await RemoveKeyAsync();

        await TestWaits.WaitForHandshakeAsync(server, ShortWait);
        (await ObservedAsync()).Should().Contain("| Connected |");
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_fresh_mdns_record_without_api_encryption_lets_a_waiting_node_dial()
    {
        await using var server = new MockESPHomeServer();
        server.Start();
        await plugin.StartAsync(default);
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null, apiEncryptionAdvertised: true);
        await TestWaits.WaitUntilAsync(async () => (await ObservedAsync()).Contains("Encryption key required"), "the key-required status");
        server.ConnectionsAccepted.Should().Be(0);

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null, apiEncryptionAdvertised: false);

        await TestWaits.WaitForHandshakeAsync(server, ShortWait);
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task Removing_the_key_closes_the_live_encrypted_session()
    {
        await using var server = new MockESPHomeServer(noisePsk: key);
        server.Start();
        await plugin.StartAsync(default);
        await SetKeyAsync(Convert.ToBase64String(key));
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitForHandshakeAsync(server);

        await RemoveKeyAsync();

        await TestWaits.WaitUntilAsync(async () => (await ObservedAsync()).Contains("Encryption key required"), "the key-required status");
        server.HandshakesCompleted.Should().Be(1);
        server.PlaintextAttempts.Should().Be(1, "after removal one plaintext Hello finds out the node still requires encryption");
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_node_whose_hello_carries_another_mac_is_refused()
    {
        await using var server = new MockESPHomeServer(noisePsk: key) { NodeMac = "a4cf12000000" };
        server.Start();
        await plugin.StartAsync(default);
        await SetKeyAsync(Convert.ToBase64String(key));

        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(async () => (await ObservedAsync()).Contains("A different node answers at this address"), "the node-mismatch status");

        server.ReceivedMessages.Should().BeEmpty("no API message goes to a node that is not the expected one");
        await plugin.StopAsync(default);
    }

    [Theory]
    [InlineData(true, false, false, "Encrypted")]
    [InlineData(true, true, true, "Encrypted")]
    [InlineData(false, true, false, "WaitForKey")]
    [InlineData(false, false, true, "WaitForKey")]
    [InlineData(false, false, false, "Plaintext")]
    public void A_stored_key_always_encrypts_and_a_keyless_encrypted_node_waits(bool hasKey, bool advertised, bool learned, string expected)
    {
        ESPHomeApiClient.ChooseTransport(hasKey, advertised, learned).ToString().Should().Be(expected);
    }

    [Theory]
    [InlineData("a4cf12ab34cd", "a4cf12ab34cd")]
    [InlineData("A4:CF:12:AB:34:CD", "a4cf12ab34cd")]
    [InlineData("192.0.2.10", null)]
    [InlineData("living-room", null)]
    public void Only_a_mac_shaped_node_id_is_checked_against_the_hello(string sourceId, string? expected)
    {
        DeviceConnection.ExpectedMacOf(sourceId).Should().Be(expected);
    }

    [Fact]
    public async Task Removing_the_key_during_a_handshake_abandons_that_handshake()
    {
        await using var server = new MockESPHomeServer(noisePsk: key) { HandshakeDelay = TimeSpan.FromSeconds(2) };
        server.Start();
        await plugin.StartAsync(default);
        await SetKeyAsync(Convert.ToBase64String(key));
        await plugin.ConnectToDeviceAsync(Node, "127.0.0.1", server.Port, null);
        await TestWaits.WaitUntilAsync(() => server.EncryptedAttempts == 1, "the encrypted hello");

        await RemoveKeyAsync();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(3.5);
        while (DateTime.UtcNow < deadline)
        {
            (await ObservedAsync()).Should().NotContain("Connected (encrypted)", "a removed key must not open a session");
            await Task.Delay(50);
        }
        (await ObservedAsync()).Should().Contain("Encryption key required");
        server.ReceivedMessages.Should().BeEmpty();
        await plugin.StopAsync(default);
    }

    [Fact]
    public async Task A_read_in_flight_during_a_removal_does_not_put_the_removed_key_back()
    {
        var store = new ObjectStorageNodeKeyStore(storage, NullLogger.Instance);
        await store.SetKeyAsync(Node, key, default);
        storage.ReadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inFlight = store.GetKeyAsync(Node, default);

        await store.RemoveKeyAsync(Node, default);
        storage.ReadGate.SetResult();
        (await inFlight).Should().Equal(key, "the read started before the removal");

        storage.ReadGate = null;
        storage.FailReads = true;
        await store.Invoking(s => s.GetKeyAsync(Node, default)).Should().ThrowAsync<ApiKeyUnavailableException>(
            "the removal is newer than the read, so no key is cached to fall back on");
    }

    private async Task RemoveKeyAsync()
    {
        var remove = plugin.InstanceActionFlows.Single(f => f.ActionId == "remove-api-key");
        await remove.SubmitAsync(ESPHomeRemoveApiKeyActionFlow.StepForm,
            new Dictionary<string, object?> { [ESPHomeRemoveApiKeyActionFlow.FieldNode] = Node }, Context(), default);
    }

    private async Task<ConfigFlowResult> SetKeyAsync(string candidate)
    {
        var flow = plugin.InstanceActionFlows.Single(f => f.ActionId == "set-api-key");
        return await flow.SubmitAsync(ESPHomeSetApiKeyActionFlow.StepForm,
            new Dictionary<string, object?>
            {
                [ESPHomeSetApiKeyActionFlow.FieldNode] = Node,
                [ESPHomeSetApiKeyActionFlow.FieldKey] = candidate,
            },
            Context(), default);
    }

    private async Task<string> ObservedAsync() => (await plugin.BuildViewAsync("observed", default))!.Payload;

    private InstanceActionContext Context() => new()
    {
        FlowId = "flow-1",
        UserId = Guid.NewGuid(),
        PluginInstanceId = Guid.NewGuid(),
        ActionId = "set-api-key",
        PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
        HostServices = host,
    };
}

public sealed class NoiseFrameTransportTests
{
    private static readonly byte[] Psk = RandomNumberGenerator.GetBytes(32);

    [Fact]
    public async Task A_handshake_frame_over_the_limit_is_refused()
    {
        await using var pair = await SocketPair.OpenAsync();
        var handshake = NoiseFrameTransport.HandshakeAsync(pair.Client, Psk, CancellationToken.None);
        await pair.Node.ReadExactlyAsync(new byte[3 + 3 + 1 + 48]);

        await pair.Node.WriteAsync(new byte[] { 0x01, 0x02, 0x01 });

        (await handshake.Invoking(h => h).Should().ThrowAsync<ApiFramingException>()).WithMessage("*exceeds*");
    }

    [Fact]
    public async Task A_refusal_other_than_a_mac_failure_is_a_handshake_error_not_a_rejected_key()
    {
        await using var pair = await SocketPair.OpenAsync();
        var handshake = NoiseFrameTransport.HandshakeAsync(pair.Client, Psk, CancellationToken.None);
        await pair.Node.ReadExactlyAsync(new byte[3 + 3 + 1 + 48]);

        await pair.Node.WriteAsync((byte[])[0x01, 0x00, 0x02, 0x01, 0x00]);
        await pair.Node.WriteAsync((byte[])[0x01, 0x00, 0x19, 0x01, .. "Bad handshake packet len"u8]);

        var thrown = await handshake.Invoking(h => h).Should().ThrowAsync<ApiFramingException>();
        thrown.Which.Should().NotBeOfType<ApiEncryptionException>();
        thrown.WithMessage("*Bad handshake packet len*");
    }

    public static TheoryData<string, Func<NoiseTestResponder.TestCipher, byte[]>> BrokenFrames => new()
    {
        { "a message length past the decrypted bytes", send => Frame(send.Seal([0x00, 0x08, 0x00, 0x05, 0x01])) },
        { "a decrypted frame shorter than its header", send => Frame(send.Seal([0x00, 0x08])) },
        { "a tampered ciphertext", send => Tamper(Frame(send.Seal([0x00, 0x08, 0x00, 0x00]))) },
        { "a ciphertext shorter than its tag", _ => Frame(new byte[10]) },
        { "a plaintext preamble mid-session", _ => [0x00, 0x00, 0x08] },
    };

    [Theory]
    [MemberData(nameof(BrokenFrames))]
    public async Task A_frame_that_breaks_the_encrypted_framing_is_refused(string violation, Func<NoiseTestResponder.TestCipher, byte[]> frame)
    {
        await using var pair = await SocketPair.OpenAsync();
        var handshake = NoiseFrameTransport.HandshakeAsync(pair.Client, Psk, CancellationToken.None);
        var (_, send) = await RespondAsync(pair.Node);
        var transport = await handshake;

        await pair.Node.WriteAsync(frame(send));

        await transport.Invoking(t => t.ReadAsync(CancellationToken.None).AsTask())
            .Should().ThrowAsync<ApiFramingException>($"{violation} leaves nothing later on the stream trustworthy");
    }

    [Fact]
    public async Task A_disposed_session_neither_decrypts_nor_encrypts()
    {
        await using var pair = await SocketPair.OpenAsync();
        var handshake = NoiseFrameTransport.HandshakeAsync(pair.Client, Psk, CancellationToken.None);
        var (_, send) = await RespondAsync(pair.Node);
        var transport = await handshake;

        transport.Dispose();
        await pair.Node.WriteAsync(Frame(send.Seal([0x00, 0x08, 0x00, 0x00])));

        await transport.Invoking(t => t.ReadAsync(CancellationToken.None).AsTask()).Should().ThrowAsync<ApiFramingException>();
        await transport.Invoking(t => t.WriteAsync(7, [], CancellationToken.None).AsTask()).Should().ThrowAsync<ApiFramingException>();
    }

    [Fact]
    public async Task A_message_too_large_for_one_encrypted_frame_is_refused_before_it_is_sent()
    {
        await using var pair = await SocketPair.OpenAsync();
        var handshake = NoiseFrameTransport.HandshakeAsync(pair.Client, Psk, CancellationToken.None);
        await RespondAsync(pair.Node);
        var transport = await handshake;

        await transport.Invoking(t => t.WriteAsync(1, new byte[ushort.MaxValue - 19], CancellationToken.None).AsTask())
            .Should().ThrowAsync<ArgumentException>();
    }

    private static async Task<(NoiseTestResponder.TestCipher Receive, NoiseTestResponder.TestCipher Send)> RespondAsync(NetworkStream node)
    {
        var opening = new byte[3 + 3 + 1 + 48];
        await node.ReadExactlyAsync(opening);
        var responder = new NoiseTestResponder(Psk, [.. "NoiseAPIInit"u8, 0x00, 0x00]);
        responder.ReadMessage1(opening.AsSpan(7));
        await node.WriteAsync(Frame([0x01, .. "node\0"u8]));
        await node.WriteAsync(Frame([0x00, .. responder.WriteMessage2()]));
        return responder.Split();
    }

    private static byte[] Frame(byte[] body)
    {
        var frame = new byte[3 + body.Length];
        frame[0] = 0x01;
        BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(1), (ushort)body.Length);
        body.CopyTo(frame, 3);
        return frame;
    }

    private static byte[] Tamper(byte[] frame)
    {
        frame[^1] ^= 0x01;
        return frame;
    }

    private sealed class SocketPair : IAsyncDisposable
    {
        private readonly TcpListener listener;
        private readonly TcpClient client;
        private readonly TcpClient node;

        private SocketPair(TcpListener listener, TcpClient client, TcpClient node)
        {
            this.listener = listener;
            this.client = client;
            this.node = node;
        }

        public NetworkStream Client => client.GetStream();
        public NetworkStream Node => node.GetStream();

        public static async Task<SocketPair> OpenAsync()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
            var node = await listener.AcceptTcpClientAsync();
            return new SocketPair(listener, client, node);
        }

        public ValueTask DisposeAsync()
        {
            client.Dispose();
            node.Dispose();
            listener.Stop();
            listener.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
