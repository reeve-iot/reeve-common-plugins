using AwesomeAssertions;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Reeve.Plugins.HomeKitController.Protocol;
using Xunit;

namespace Reeve.Plugins.HomeKitController.Tests;

public sealed class InstanceRemovalTests : IAsyncDisposable
{
    private static readonly Guid Instance = Guid.NewGuid();
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(30);

    private readonly FakeOwnership ownership = new();
    private readonly TestHost host;
    private readonly List<HomeKitControllerPlugin> plugins = [];

    public InstanceRemovalTests()
    {
        host = new TestHost(ownership: ownership);
    }

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    private HomeKitPairingStore Store => new(host.Storage, Instance);

    public async ValueTask DisposeAsync()
    {
        foreach (var plugin in plugins)
        {
            await plugin.DisposeAsync();
        }

        host.Dispose();
    }

    [Fact]
    public async Task A_pairing_that_has_not_sent_its_key_is_stopped_by_the_deletion()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connector = new WaitingConnector(reached);
        var plugin = Plugin(connector, new FakeResolver());

        var pairing = PairAsync(plugin);
        await reached.Task.WaitAsync(Guard, Cancel);
        await plugin.OnInstanceRemovingAsync(Cancel);

        (await pairing.WaitAsync(Guard, Cancel)).Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("being deleted");
        (await Store.LoadAsync(Cancel)).Should().BeNull();
    }

    [Fact]
    public async Task A_pairing_that_has_sent_its_key_is_finished_and_then_withdrawn()
    {
        await using var accessory = new ScriptedAccessory();
        var plugin = Plugin(accessory);
        Task? removal = null;
        accessory.KeysReceived = () => removal = plugin.OnInstanceRemovingAsync(Cancel);
        accessory.ReplyTlv(new Tlv8().Add(TlvType.State, 2));

        var paired = await PairAsync(plugin).WaitAsync(Guard, Cancel);
        await removal!.WaitAsync(Guard, Cancel);

        paired.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("being deleted");
        (await accessory.Requests.ReadAsync(Cancel)).Target.Should().Be("/pairings");
        (await Store.LoadAsync(Cancel)).Should().BeNull();
    }

    [Fact]
    public async Task A_deletion_that_cannot_wait_for_the_pairing_any_longer_is_not_reported_as_released()
    {
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var plugin = Plugin(new WaitingConnector(reached, release.Task), new FakeResolver());
        using var bound = new CancellationTokenSource();

        var pairing = PairAsync(plugin);
        await reached.Task.WaitAsync(Guard, Cancel);
        var removal = plugin.OnInstanceRemovingAsync(bound.Token);
        await bound.CancelAsync();

        await FluentActions.Awaiting(() => removal.WaitAsync(Guard, Cancel)).Should().ThrowAsync<OperationCanceledException>();
        release.SetResult();
        await pairing.WaitAsync(Guard, Cancel);
    }

    [Fact]
    public async Task No_pairing_starts_once_the_deletion_has_begun()
    {
        await using var accessory = new ScriptedAccessory();
        var plugin = Plugin(accessory);
        await plugin.OnInstanceRemovingAsync(Cancel);

        var result = await PairAsync(plugin);

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("being deleted");
        accessory.SetupMethod.Should().BeNull();
    }

    [Fact]
    public async Task A_pairing_asked_of_a_deleted_instance_that_is_already_closed_is_refused()
    {
        await using var accessory = new ScriptedAccessory();
        var plugin = Plugin(accessory);
        await plugin.OnInstanceRemovingAsync(Cancel);
        await plugin.DisposeAsync();

        (await PairAsync(plugin)).Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("being deleted");
    }

    [Fact]
    public async Task A_pairing_removed_elsewhere_counts_as_released_once_the_accessory_has_proven_its_identity()
    {
        await using var accessory = new ScriptedAccessory();
        await Store.SaveAsync(NoLongerHeld(accessory), Cancel);

        await Plugin(accessory).OnInstanceRemovingAsync(Cancel);

        (await Store.LoadAsync(Cancel)).Should().BeNull();
    }

    [Theory]
    [InlineData((int)Forgery.VerifySignature, false)]
    [InlineData((int)Forgery.Identity, false)]
    [InlineData((int)Forgery.None, true)]
    public async Task A_refusal_without_that_proof_fails_and_keeps_the_keys(int forgery, bool refusesUnpaired)
    {
        await using var accessory = new ScriptedAccessory((Forgery)forgery) { RefusesUnpaired = refusesUnpaired };
        await Store.SaveAsync(NoLongerHeld(accessory), Cancel);

        await FluentActions.Awaiting(() => Plugin(accessory).OnInstanceRemovingAsync(Cancel)).Should().ThrowAsync<HapProtocolException>();

        (await Store.LoadAsync(Cancel)).Should().NotBeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removal_another_call_was_faster_with_counts_as_released(bool answers)
    {
        await using var accessory = new ScriptedAccessory();
        await Store.SaveAsync(accessory.Pairing, Cancel);

        var removal = Plugin(accessory).OnInstanceRemovingAsync(Cancel);
        await accessory.Requests.ReadAsync(Cancel);
        accessory.ForgetController();
        if (answers)
        {
            accessory.ReplyTlv(new Tlv8().Add(TlvType.State, 2).Add(TlvType.Error, (byte)HapPairingError.Authentication));
        }
        else
        {
            accessory.HangUp();
        }

        await removal.WaitAsync(Guard, Cancel);
        (await Store.LoadAsync(Cancel)).Should().BeNull();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removal_whose_keys_another_call_has_deleted_meanwhile_counts_as_released(bool answers)
    {
        await using var accessory = new ScriptedAccessory();
        await Store.SaveAsync(accessory.Pairing, Cancel);

        var removal = Plugin(accessory).OnInstanceRemovingAsync(Cancel);
        await accessory.Requests.ReadAsync(Cancel);
        await Store.DeleteAsync(Cancel);
        accessory.RefusesUnpaired = true;
        if (answers)
        {
            accessory.ReplyTlv(new Tlv8().Add(TlvType.State, 2).Add(TlvType.Error, (byte)HapPairingError.Authentication));
        }
        else
        {
            accessory.HangUp();
        }

        await removal.WaitAsync(Guard, Cancel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_removal_the_accessory_refused_or_never_confirmed_fails_while_it_still_holds_the_pairing(bool answers)
    {
        await using var accessory = new ScriptedAccessory();
        await Store.SaveAsync(accessory.Pairing, Cancel);

        var removal = Plugin(accessory).OnInstanceRemovingAsync(Cancel);
        await accessory.Requests.ReadAsync(Cancel);
        if (answers)
        {
            accessory.ReplyTlv(new Tlv8().Add(TlvType.State, 2).Add(TlvType.Error, (byte)HapPairingError.Authentication));
        }
        else
        {
            accessory.HangUp();
        }

        await FluentActions.Awaiting(() => removal.WaitAsync(Guard, Cancel)).Should().ThrowAsync<HapProtocolException>();
        (await Store.LoadAsync(Cancel)).Should().NotBeNull();
    }

    [Fact]
    public async Task A_running_instance_whose_pairing_was_removed_elsewhere_is_unhealthy()
    {
        await using var accessory = new ScriptedAccessory();
        await Store.SaveAsync(NoLongerHeld(accessory), Cancel);
        var plugin = Plugin(accessory);

        await plugin.StartAsync(CancellationToken.None);

        await ownership.Released.CountAsync(1, "The end of the first attempt");
        plugin.GetHealth().Status.Should().Be(PluginHealthStatus.Unhealthy);
    }

    private static HapPairing NoLongerHeld(ScriptedAccessory accessory)
    {
        var (privateKey, publicKey) = HapCrypto.GenerateSigningKey();
        return accessory.Pairing with { ControllerPrivateKey = privateKey, ControllerPublicKey = publicKey };
    }

    private HomeKitControllerPlugin Plugin(ScriptedAccessory accessory) => Plugin(
        new HapConnector(Guard), new FakeResolver { Address = accessory.Endpoint.Host, Port = accessory.Endpoint.Port });

    private HomeKitControllerPlugin Plugin(IHapConnector connector, IHapEndpointResolver resolver)
    {
        var plugin = new HomeKitControllerPlugin(Instance, new Dictionary<string, string> { ["Host"] = "192.0.2.40", ["Port"] = "51826" }, host)
        {
            Connector = connector,
            EndpointResolver = resolver,
            RejectedRetryInterval = TimeSpan.FromMilliseconds(5),
            Backoff = _ => TimeSpan.FromMilliseconds(5),
        };
        plugins.Add(plugin);
        return plugin;
    }

    private Task<ConfigFlowResult> PairAsync(HomeKitControllerPlugin plugin)
    {
        var flow = plugin.InstanceActionFlows.Single(candidate => candidate.ActionId == "pair");
        return flow.SubmitAsync(flow.StartStep.Id, new Dictionary<string, object?> { ["SetupCode"] = ScriptedAccessory.SetupCode }, new InstanceActionContext
        {
            FlowId = "flow",
            UserId = Guid.NewGuid(),
            PluginInstanceId = Instance,
            ActionId = "pair",
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = host,
        }, CancellationToken.None);
    }

    private sealed class WaitingConnector(TaskCompletionSource reached, Task? uncancellable = null) : IHapConnector
    {
        public async Task<HapPairing> PairAsync(
            HapEndpoint endpoint, string setupCode, string controllerPairingId, Func<HapPairing, Task> keepUnconfirmed, CancellationToken cancellationToken)
        {
            reached.TrySetResult();
            await (uncancellable ?? Task.Delay(Timeout.Infinite, cancellationToken));
            throw new HapProtocolException("The accessory never answered.");
        }

        public Task<IHapSession> ConnectAsync(HapEndpoint endpoint, HapPairing pairing, CancellationToken cancellationToken) =>
            throw new HapProtocolException("No accessory answers.");
    }
}
