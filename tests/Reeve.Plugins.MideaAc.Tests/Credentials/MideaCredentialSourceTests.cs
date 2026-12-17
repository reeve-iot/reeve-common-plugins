using System.Net;
using System.Net.Sockets;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions.Cluster;
using Reeve.PluginAbstractions.ObjectStorage;
using Reeve.Plugins.MideaAc;
using Reeve.Plugins.MideaAc.Cloud;
using Reeve.Plugins.MideaAc.Credentials;
using Reeve.Plugins.MideaAc.Discovery;

namespace Reeve.Plugins.MideaAc.Tests.Credentials;

public class MideaCredentialSourceTests
{
    private const ulong DeviceId = 123456789012345;

    private const string SyntheticToken =
        "aaaaaaaabbbbbbbbccccccccddddddddeeeeeeeeffffffff00000000111111112222222233333333444444445555555566666666777777778888888899999999";

    private const string SyntheticKey = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    private const string OtherToken =
        "bbbbbbbbbbbbbbbbccccccccddddddddeeeeeeeeffffffff00000000111111112222222233333333444444445555555566666666777777778888888899999999";

    [Fact]
    public async Task Manual_credentials_are_used_and_the_cloud_is_never_called()
    {
        var cloud = new CountingCloud();
        var source = NewSource(ManualConfig(), cloud);

        var credentials = await source.GetAsync(CancellationToken.None);

        credentials.Origin.Should().Be(MideaCredentialOrigin.Manual);
        credentials.Token.Should().Be(SyntheticToken);
        cloud.Calls.Should().Be(0, "the manual path is the air-gapped path");
    }

    [Fact]
    public async Task Stored_credentials_are_used_without_calling_the_cloud()
    {
        var cloud = new CountingCloud();
        var storage = new FakeObjectStorage();
        var source = NewSource(AutoConfig(), cloud, storage);

        await source.GetAsync(CancellationToken.None);
        cloud.Calls.Should().Be(1);

        var afterRestart = NewSource(AutoConfig(), cloud, storage);
        var credentials = await afterRestart.GetAsync(CancellationToken.None);

        credentials.Origin.Should().Be(MideaCredentialOrigin.Stored);
        cloud.Calls.Should().Be(1, "a restart must not produce a second cloud call");
    }

    [Fact]
    public async Task A_fetched_credential_is_stored_encrypted_at_rest()
    {
        var storage = new FakeObjectStorage();

        await NewSource(AutoConfig(), new CountingCloud(), storage).GetAsync(CancellationToken.None);

        storage.Writes.Should().ContainSingle();
        storage.Writes[0].Options.Sensitive.Should().BeTrue("PutOptions(Sensitive: true) is AES-256-GCM at rest");
        storage.Writes[0].Key.Should().Contain(DeviceId.ToString(),
            "keyed by device id, so a DHCP change does not orphan the credential");
    }

    [Fact]
    public async Task Without_object_storage_the_plugin_still_works_it_just_does_not_cache()
    {
        var cloud = new CountingCloud();

        var source = NewSource(AutoConfig(), cloud, storage: null);
        var credentials = await source.GetAsync(CancellationToken.None);

        credentials.Token.Should().Be(SyntheticToken);
        cloud.Calls.Should().Be(1, "no storage is a missing cache, not a broken plugin");
    }

    [Fact]
    public async Task The_device_id_is_discovered_when_the_operator_did_not_supply_one()
    {
        var discovery = new CountingDiscovery();
        var source = NewSource(AutoConfig(), new CountingCloud(), transport: discovery);

        var credentials = await source.GetAsync(CancellationToken.None);

        credentials.DeviceId.Should().Be(DeviceId);
        discovery.Calls.Should().Be(1, "the id comes from the device, not from the operator");
    }

    [Fact]
    public async Task A_configured_device_id_means_no_discovery_at_all()
    {
        var discovery = new CountingDiscovery();
        var config = AutoConfig(deviceId: DeviceId.ToString());

        await NewSource(config, new CountingCloud(), transport: discovery).GetAsync(CancellationToken.None);

        discovery.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_second_acquisition_within_the_hour_is_refused()
    {
        var cloud = new CountingCloud(failWith: () => new MideaCloudException("cloud is down"));
        var now = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);
        var source = NewSource(AutoConfig(), cloud, clock: () => now);

        await Refuses(source);
        cloud.Calls.Should().Be(1);

        now = now.AddMinutes(59);
        var second = await Refuses(source);
        second.Message.Should().Contain("one attempt per hour");
        cloud.Calls.Should().Be(1, "the fuse must block before any request leaves");
    }

    [Fact]
    public async Task After_the_hour_has_passed_one_more_attempt_is_allowed()
    {
        var cloud = new CountingCloud(failWith: () => new MideaCloudException("cloud is down"));
        var now = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);
        var source = NewSource(AutoConfig(), cloud, clock: () => now);

        await Refuses(source);
        now = now.AddMinutes(61);
        await Refuses(source);

        cloud.Calls.Should().Be(2, "exactly one more attempt, not a burst");
    }

    [Fact]
    public async Task Ten_rejected_handshakes_buy_exactly_one_cloud_call()
    {
        var cloud = new CountingCloud();
        var storage = new FakeObjectStorage();
        storage.Seed(DeviceId, SyntheticToken, SyntheticKey);

        var now = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);
        var source = NewSource(AutoConfig(deviceId: DeviceId.ToString()), cloud, storage, clock: () => now);

        (await source.GetAsync(CancellationToken.None)).Origin.Should().Be(MideaCredentialOrigin.Stored);
        cloud.Calls.Should().Be(0);

        for (var i = 0; i < 10; i++)
        {
            try
            {
                await source.RenewAfterDeviceRejectionAsync(CancellationToken.None);
            }
            catch (MideaCredentialException)
            {
            }
        }

        cloud.Calls.Should().Be(1, "one renewal, then Degraded — never a loop");
    }

    [Fact]
    public async Task A_freshly_fetched_token_that_the_device_rejects_does_not_buy_a_second_fetch()
    {
        var cloud = new CountingCloud();
        var now = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);
        var source = NewSource(AutoConfig(), cloud, new FakeObjectStorage(), clock: () => now);

        await source.GetAsync(CancellationToken.None);
        cloud.Calls.Should().Be(1);

        var thrown = await Refuses(source, renew: true);

        thrown.Message.Should().Contain("one attempt per hour");
        cloud.Calls.Should().Be(1);
    }

    [Fact]
    public async Task A_silent_device_is_probed_again_on_every_attempt()
    {
        var silent = new SilentDevice();
        var now = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);
        var source = NewSource(AutoConfig(), new CountingCloud(), transport: silent, clock: () => now);

        await Silent(source);
        now = now.AddSeconds(30);
        await Silent(source);
        now = now.AddMinutes(2);
        await Silent(source);

        silent.Probes.Should().Be(3, "a failed discovery is never remembered beyond the attempt that saw it");
    }

    [Fact]
    public async Task A_device_that_answers_on_the_next_attempt_connects_with_no_wait()
    {
        var device = new SilentDevice { AnswersAfterwards = new CountingDiscovery() };
        var now = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);
        var source = NewSource(AutoConfig(), new CountingCloud(), transport: device, clock: () => now);

        await Silent(source);
        now = now.AddSeconds(5);

        var credentials = await source.GetAsync(CancellationToken.None);

        credentials.DeviceId.Should().Be(123456789012345);
        source.LastFailure.Should().BeNull();
        device.Probes.Should().Be(2);
    }

    [Fact]
    public async Task An_unreachable_device_is_probed_again_on_the_next_attempt()
    {
        var unreachable = new SilentDevice { RefuseSendWith = SocketError.HostUnreachable };
        var source = NewSource(AutoConfig(), new CountingCloud(), transport: unreachable);

        await Silent(source);
        await Silent(source);

        unreachable.Probes.Should().Be(2);
    }

    [Fact]
    public async Task A_discovery_that_failed_does_not_start_the_credential_fuse()
    {
        var device = new SilentDevice { AnswersAfterwards = new CountingDiscovery() };
        var now = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);
        var cloud = new CountingCloud();
        var source = NewSource(AutoConfig(), cloud, transport: device, clock: () => now);

        await Silent(source);
        await source.GetAsync(CancellationToken.None);

        cloud.Calls.Should().Be(1);
    }

    [Fact]
    public async Task What_the_device_says_when_it_answers_replaces_the_stale_silence()
    {
        var device = new SilentDevice { AnswersAfterwards = new CountingDiscovery { DeviceType = 0xA1 } };
        var now = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);
        var source = NewSource(AutoConfig(), new CountingCloud(), transport: device, clock: () => now);

        await Silent(source);
        source.LastFailure.Should().Contain("did not answer");

        var thrown = await Refuses(source);

        (source.LastFailure ?? thrown.Message).Should().Contain("0xA1").And.NotContain("did not answer");
    }

    [Fact]
    public async Task A_probe_the_caller_cancelled_does_not_spend_the_window()
    {
        using var stopping = new CancellationTokenSource();
        var silent = new SilentDevice { CancelOnProbe = stopping };
        var now = new DateTimeOffset(2026, 7, 31, 12, 0, 0, TimeSpan.Zero);
        var source = NewSource(AutoConfig(), new CountingCloud(), transport: silent, clock: () => now);

        Func<Task> cancelled = async () => await source.GetAsync(stopping.Token);
        await cancelled.Should().ThrowAsync<OperationCanceledException>();

        silent.CancelOnProbe = null;
        await Silent(source);

        silent.Probes.Should().Be(2, "a cancelled probe learned nothing about the device");
    }

    [Fact]
    public async Task Manual_credentials_are_never_renewed_or_overwritten()
    {
        var cloud = new CountingCloud();
        var storage = new FakeObjectStorage();
        var source = NewSource(ManualConfig(), cloud, storage);

        await source.GetAsync(CancellationToken.None);

        var thrown = await Refuses(source, renew: true);
        thrown.Message.Should().Contain("will not overwrite");
        cloud.Calls.Should().Be(0, "zero cloud calls");
        storage.Writes.Should().BeEmpty("zero writes — the operator's value is not persisted either");
    }

    [Fact]
    public async Task The_store_refuses_to_persist_a_manual_credential_even_if_asked_directly()
    {
        var store = new MideaCredentialStore(new FakeObjectStorage(), NullLogger.Instance);

        var act = async () => await store.SaveAsync(
            new MideaCredentials
            {
                DeviceId = DeviceId, Token = SyntheticToken, Key = SyntheticKey,
                Origin = MideaCredentialOrigin.Manual,
            },
            CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Fact]
    public async Task A_rejected_token_is_replaced_and_the_dead_one_is_dropped_from_storage()
    {
        var cloud = new CountingCloud();
        var storage = new FakeObjectStorage();
        storage.Seed(DeviceId, SyntheticToken, SyntheticKey);
        var source = NewSource(AutoConfig(deviceId: DeviceId.ToString()), cloud, storage);

        (await source.GetAsync(CancellationToken.None)).Token.Should().Be(SyntheticToken);
        cloud.NextToken = OtherToken;

        var renewed = await source.RenewAfterDeviceRejectionAsync(CancellationToken.None);

        renewed.Token.Should().Be(OtherToken);
        storage.Deletes.Should().ContainSingle(
            "the rejected pair must go, or every future acquisition short-circuits back to it");
    }

    [Fact]
    public async Task Nothing_except_a_device_rejection_can_reach_the_renewal_path()
    {
        var cloud = new CountingCloud();
        var storage = new FakeObjectStorage();
        var source = NewSource(AutoConfig(), cloud, storage);

        await source.GetAsync(CancellationToken.None);
        cloud.Calls.Should().Be(1);

        foreach (var _ in Enumerable.Range(0, 5))
        {
            var again = await source.GetAsync(CancellationToken.None);
            again.Token.Should().Be(SyntheticToken);
        }

        cloud.Calls.Should().Be(1, "transport failures must not consume the cloud budget");
        storage.Deletes.Should().BeEmpty("nor invalidate a credential that was never rejected");
    }

    [Fact]
    public async Task Without_the_http_outbound_grant_the_failure_says_which_permission_is_missing()
    {
        var source = new MideaCredentialSource(
            AutoConfig(), new MideaCredentialStore(null, NullLogger.Instance),
            () => null, NewDiscovery(new CountingDiscovery()), null, NullLogger.Instance);

        var thrown = await Refuses(source);

        thrown.Message.Should().Contain("http.outbound").And.Contain("manually");
        source.LastFailure.Should().Contain("http.outbound");
    }


    [Fact]
    public async Task Two_replicas_without_credentials_produce_exactly_one_cloud_call()
    {
        var cloud = new CountingCloud();
        var storage = new FakeObjectStorage();
        var shared = new SharedOwnership();

        var first = NewSource(AutoConfig(), cloud, storage, ownership: shared.ForReplica());
        var second = NewSource(AutoConfig(), cloud, storage, ownership: shared.ForReplica());

        var a = await first.GetAsync(CancellationToken.None);

        var b = await second.GetAsync(CancellationToken.None);

        cloud.Calls.Should().Be(1, "exactly one cloud call across the fleet");
        b.Token.Should().Be(a.Token);
    }

    [Fact]
    public async Task A_replica_that_cannot_take_the_lease_waits_and_then_reads_what_the_peer_wrote()
    {
        var cloud = new CountingCloud();
        var storage = new FakeObjectStorage();
        var shared = new SharedOwnership();

        var peerLease = await shared.ForReplica()
            .TryAcquireAsync(MideaCredentialSource.AcquisitionLeaseResourceId, CancellationToken.None);
        peerLease.Should().NotBeNull();

        var follower = NewSource(AutoConfig(), cloud, storage, ownership: shared.ForReplica(),
            delay: (_, _) =>
            {
                storage.Seed(DeviceId, SyntheticToken, SyntheticKey);
                return Task.CompletedTask;
            });

        var credentials = await follower.GetAsync(CancellationToken.None);

        credentials.Origin.Should().Be(MideaCredentialOrigin.Stored);
        cloud.Calls.Should().Be(0, "the follower must never make its own call");
    }

    [Fact]
    public async Task A_non_air_conditioner_at_that_address_is_refused_before_any_cloud_call()
    {
        var cloud = new CountingCloud();
        var discovery = new CountingDiscovery { DeviceType = 0xA1 };

        var thrown = await Refuses(NewSource(AutoConfig(), cloud, transport: discovery));

        thrown.Message.Should().Contain("0xA1").And.Contain("0xAC");
        cloud.Calls.Should().Be(0);
    }

    [Fact]
    public async Task A_v2_device_is_refused_with_the_reason_rather_than_a_confusing_handshake_failure()
    {
        var discovery = new CountingDiscovery { ProtocolVersion = 2 };

        var thrown = await Refuses(NewSource(AutoConfig(), new CountingCloud(), transport: discovery));

        thrown.Message.Should().Contain("V2").And.Contain("V3");
    }

    private static async Task<MideaCredentialException> Refuses(MideaCredentialSource source, bool renew = false)
    {
        Func<Task> act = renew
            ? async () => await source.RenewAfterDeviceRejectionAsync(CancellationToken.None)
            : async () => await source.GetAsync(CancellationToken.None);

        return (await act.Should().ThrowAsync<MideaCredentialException>()).Which;
    }

    private static async Task<MideaDiscoveryException> Silent(MideaCredentialSource source)
    {
        Func<Task> act = async () => await source.GetAsync(CancellationToken.None);
        return (await act.Should().ThrowAsync<MideaDiscoveryException>()).Which;
    }

    private static MideaAcConfig ManualConfig() => MideaAcConfig.Parse(new Dictionary<string, string>
    {
        ["DeviceIp"] = "192.0.2.33",
        ["Token"] = SyntheticToken,
        ["Key"] = SyntheticKey,
        ["DeviceId"] = DeviceId.ToString(),
    });

    private static MideaAcConfig AutoConfig(string? deviceId = null)
    {
        var config = new Dictionary<string, string> { ["DeviceIp"] = "192.0.2.33" };
        if (deviceId is not null)
        {
            config["DeviceId"] = deviceId;
        }

        return MideaAcConfig.Parse(config);
    }

    private static MideaCredentialSource NewSource(
        MideaAcConfig config,
        CountingCloud cloud,
        FakeObjectStorage? storage = null,
        IMideaDatagramTransport? transport = null,
        IPluginConnectionOwnership? ownership = null,
        Func<DateTimeOffset>? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(config,
            new MideaCredentialStore(storage, NullLogger.Instance),
            () => cloud,
            NewDiscovery(transport ?? new CountingDiscovery()),
            ownership,
            NullLogger.Instance,
            clock,
            delay ?? ((_, _) => Task.CompletedTask));

    private static MideaDiscoveryClient NewDiscovery(IMideaDatagramTransport transport) =>
        new(() => transport, NullLogger.Instance);

    private sealed class SilentDevice : IMideaDatagramTransport
    {
        public int Probes { get; private set; }

        public SocketError? RefuseSendWith { get; init; }

        public CancellationTokenSource? CancelOnProbe { get; set; }

        public IMideaDatagramTransport? AnswersAfterwards { get; init; }

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken)
        {
            Probes++;
            CancelOnProbe?.Cancel();

            return RefuseSendWith is { } error
                ? throw new SocketException((int)error)
                : ValueTask.CompletedTask;
        }

        public ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken)
        {
            if (AnswersAfterwards is { } answering && Probes > 1)
            {
                return answering.ReceiveAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException(cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingDiscovery : IMideaDatagramTransport
    {
        public int Calls { get; private set; }

        public byte DeviceType { get; init; } = 0xAC;

        public int ProtocolVersion { get; init; } = 3;

        public ValueTask SendAsync(ReadOnlyMemory<byte> datagram, CancellationToken cancellationToken)
        {
            Calls++;
            return ValueTask.CompletedTask;
        }

        public ValueTask<byte[]> ReceiveAsync(CancellationToken cancellationToken)
        {
            var reply = GoldenVectors.DiscoveryReply.Single().Bytes.ToArray();

            if (ProtocolVersion == 2)
            {
                reply = reply[8..];
            }
            else if (DeviceType != 0xAC)
            {
                reply = RebuildWithSsid(reply, "net_a1_14AC");
            }

            return ValueTask.FromResult(reply);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static byte[] RebuildWithSsid(byte[] reply, string ssid)
        {
            var body = reply[8..^16];
            var encrypted = body[40..^16];
            var plain = Reeve.Plugins.MideaAc.Protocol.MideaSecurity.DecryptCommandBody(encrypted);

            var nameLength = plain[40];
            var replacement = System.Text.Encoding.ASCII.GetBytes(ssid);
            replacement.Length.Should().Be(nameLength, "the substitute SSID must keep the layout identical");
            replacement.CopyTo(plain, 41);

            var reEncrypted = Reeve.Plugins.MideaAc.Protocol.MideaSecurity.EncryptCommandBody(plain);
            var rebuilt = reply.ToArray();
            reEncrypted.CopyTo(rebuilt, 8 + 40);
            return rebuilt;
        }
    }

    private sealed class CountingCloud(Func<Exception>? failWith = null) : IMideaCloudClient
    {
        public int Calls { get; private set; }

        public string NextToken { get; set; } = SyntheticToken;

        public Task<IReadOnlyList<MideaCloudToken>> GetTokensAsync(ulong deviceId, CancellationToken cancellationToken)
        {
            Calls++;

            if (failWith is not null)
            {
                throw failWith();
            }

            return Task.FromResult<IReadOnlyList<MideaCloudToken>>(
            [
                new MideaCloudToken { Token = NextToken, Key = SyntheticKey, FromLittleEndianUdpid = true },
            ]);
        }
    }

    private sealed class FakeObjectStorage : IObjectStorage
    {
        private readonly Dictionary<string, byte[]> objects = new(StringComparer.Ordinal);

        public List<(string Key, PutOptions Options)> Writes { get; } = [];

        public List<string> Deletes { get; } = [];

        public void Seed(ulong deviceId, string token, string key) =>
            objects["credentials/" + deviceId] =
                System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { Token = token, Key = key });

        public Task<byte[]?> GetBytesAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(objects.TryGetValue(key, out var bytes) ? bytes : null);

        public Task PutBytesAsync(string key, ReadOnlyMemory<byte> data, PutOptions? options = null, CancellationToken ct = default)
        {
            objects[key] = data.ToArray();
            Writes.Add((key, options ?? new PutOptions()));
            return Task.CompletedTask;
        }

        public Task<bool> DeleteAsync(string key, CancellationToken ct = default)
        {
            Deletes.Add(key);
            return Task.FromResult(objects.Remove(key));
        }

        public Task<bool> ExistsAsync(string key, CancellationToken ct = default) =>
            Task.FromResult(objects.ContainsKey(key));

        public async IAsyncEnumerable<string> ListKeysAsync(
            string? keyPrefix = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
        {
            foreach (var key in objects.Keys.Where(k => keyPrefix is null || k.StartsWith(keyPrefix, StringComparison.Ordinal)))
            {
                yield return key;
            }

            await Task.CompletedTask;
        }

        public Task<ObjectMetadata?> GetMetadataAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<ObjectMetadata?>(null);

        public Task<Stream?> OpenReadAsync(string key, CancellationToken ct = default) =>
            Task.FromResult<Stream?>(null);

        public Task PutStreamAsync(string key, Stream source, long? sizeHint = null, PutOptions? options = null, CancellationToken ct = default) =>
            Task.CompletedTask;

        public ObjectStorageLimits Limits => throw new NotSupportedException();
    }

}
