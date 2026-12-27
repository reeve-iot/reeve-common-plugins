using System.Text;
using AwesomeAssertions;
using Reeve.Plugins.HomeKitController.Model;
using Reeve.Plugins.HomeKitController.Protocol;

namespace Reeve.Plugins.HomeKitController.Tests;

public sealed class PairingAndSessionTests
{
    private static readonly HapCharacteristicId First = new(1, 10);
    private static readonly HapCharacteristicId Second = new(1, 11);
    private static readonly CancellationToken Cancel = TestContext.Current.CancellationToken;

    private readonly HapConnector connector = new(TimeSpan.FromSeconds(30));

    private readonly List<HapPairing> kept = [];

    private Task Keep(HapPairing pairing)
    {
        kept.Add(pairing);
        return Task.CompletedTask;
    }

    private static string Values(params string[] items) => $"{{\"characteristics\":[{string.Join(',', items)}]}}";

    [Fact]
    public async Task The_keys_from_pair_setup_open_a_session_with_the_same_accessory()
    {
        await using var accessory = new ScriptedAccessory();

        var pairing = await connector.PairAsync(accessory.Endpoint, ScriptedAccessory.SetupCode, "controller-2", Keep, Cancel);
        await using var session = await connector.ConnectAsync(accessory.Endpoint, pairing, Cancel);
        var reading = session.ReadAsync([First], Cancel);
        var request = await accessory.Requests.ReadAsync(Cancel);
        accessory.Reply("HTTP/1.1 200 OK", Values("""{"aid":1,"iid":10,"value":7}"""));

        pairing.AccessoryPairingId.Should().Be(ScriptedAccessory.PairingId);
        pairing.ControllerPairingId.Should().Be("controller-2");
        request.Target.Should().Be("/characteristics?id=1.10");
        (await reading).Values.Should().Equal(new Dictionary<HapCharacteristicId, HapValue> { [First] = HapValue.Of(7d) });
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task An_accessory_with_an_authentication_coprocessor_is_paired_with_the_method_it_expects(bool coprocessor, byte method)
    {
        await using var accessory = new ScriptedAccessory();

        await connector.PairAsync(accessory.Endpoint with { HasAuthenticationCoprocessor = coprocessor }, ScriptedAccessory.SetupCode, "controller-2", Keep, Cancel);

        accessory.SetupMethod.Should().Be(method);
    }

    [Fact]
    public async Task An_accessory_that_does_not_know_the_setup_code_is_not_paired()
    {
        await using var accessory = new ScriptedAccessory(Forgery.ServerProof);

        var act = () => connector.PairAsync(accessory.Endpoint, ScriptedAccessory.SetupCode, "controller-2", Keep, Cancel);

        (await act.Should().ThrowAsync<HapProtocolException>()).WithMessage("*could not prove that it knows the setup code*");
    }

    [Fact]
    public async Task An_accessory_whose_long_term_key_is_not_signed_by_itself_is_not_paired()
    {
        await using var accessory = new ScriptedAccessory(Forgery.SetupSignature);

        var act = () => connector.PairAsync(accessory.Endpoint, ScriptedAccessory.SetupCode, "controller-2", Keep, Cancel);

        (await act.Should().ThrowAsync<HapProtocolException>()).WithMessage("*signature is invalid*");
    }

    [Theory]
    [InlineData((int)Forgery.VerifySignature, typeof(HapPairingException), "*could not prove its identity*")]
    [InlineData((int)Forgery.Identity, typeof(HapOtherAccessoryException), "*Another accessory*Correct the accessory address*")]
    public async Task A_session_is_refused_when_another_device_answers_for_the_paired_accessory(int forgery, Type expected, string message)
    {
        await using var accessory = new ScriptedAccessory((Forgery)forgery);

        var act = () => connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        (await act.Should().ThrowAsync<HapProtocolException>().WithMessage(message)).Which.Should().BeOfType(expected);
    }

    [Fact]
    public async Task A_controller_the_accessory_does_not_know_is_told_so()
    {
        await using var accessory = new ScriptedAccessory();
        var (privateKey, publicKey) = HapCrypto.GenerateSigningKey();

        var act = () => connector.ConnectAsync(
            accessory.Endpoint, accessory.Pairing with { ControllerPrivateKey = privateKey, ControllerPublicKey = publicKey }, Cancel);

        (await act.Should().ThrowAsync<HapPairingException>()).Which.Error.Should().Be(HapPairingError.Authentication);
    }

    [Fact]
    public async Task The_late_answer_to_a_cancelled_request_is_never_taken_for_the_next_one()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);
        using var impatient = new CancellationTokenSource();

        var abandoned = session.ReadAsync([First], impatient.Token);
        await accessory.Requests.ReadAsync(Cancel);
        await impatient.CancelAsync();
        await FluentActions.Awaiting(() => abandoned).Should().ThrowAsync<OperationCanceledException>();
        accessory.Reply("HTTP/1.1 200 OK", Values("""{"aid":1,"iid":10,"value":7}"""));

        await FluentActions.Awaiting(() => session.ReadAsync([Second], Cancel)).Should().ThrowAsync<HapProtocolException>();
    }

    [Fact]
    public async Task A_characteristic_the_bridge_cannot_reach_is_named_beside_the_values_it_could_read()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        var reading = session.ReadAsync([First, Second], Cancel);
        accessory.Reply("HTTP/1.1 207 Multi-Status", Values(
            """{"aid":1,"iid":10,"value":7,"status":0}""", """{"aid":1,"iid":11,"status":-70402}"""));

        (await reading).Values.Keys.Should().Equal(First);
        (await reading).Unreachable.Should().Equal(Second);
    }

    [Fact]
    public async Task An_event_arriving_before_the_answer_reaches_the_event_stream_and_not_the_request()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        var write = session.WriteAsync([new HapWrite(First, HapValue.Of(true))], Cancel);
        var request = await accessory.Requests.ReadAsync(Cancel);
        accessory.Reply("EVENT/1.0 200 OK", Values("""{"aid":1,"iid":11,"value":3}"""));
        accessory.Reply("HTTP/1.1 204 No Content");

        await write;
        (await session.Events.ReadAsync(Cancel)).Should().Equal(new Dictionary<HapCharacteristicId, HapValue> { [Second] = HapValue.Of(3d) });
        Encoding.UTF8.GetString(request.Body).Should().Be("""{"characteristics":[{"aid":1,"iid":10,"value":true}]}""");
    }

    [Fact]
    public async Task A_refused_write_names_the_characteristic_and_the_reason()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        var write = session.WriteAsync([new HapWrite(First, HapValue.Of(true))], Cancel);
        accessory.Reply("HTTP/1.1 207 Multi-Status", Values("""{"aid":1,"iid":10,"status":-70404}"""));

        (await FluentActions.Awaiting(() => write).Should().ThrowAsync<HapCharacteristicException>()).WithMessage("*1.10*read-only*");
    }

    [Fact]
    public async Task A_tampered_frame_ends_the_session_and_the_event_stream_says_why()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        accessory.Garble();

        (await FluentActions.Awaiting(() => session.Events.Completion).Should().ThrowAsync<HapProtocolException>())
            .WithMessage("*failed its authentication check*");
        await FluentActions.Awaiting(() => session.ReadAsync([First], Cancel)).Should().ThrowAsync<HapProtocolException>();
    }

    [Fact]
    public async Task A_closed_session_refuses_a_request_in_plain_words()
    {
        await using var accessory = new ScriptedAccessory();
        var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);
        await session.DisposeAsync();

        await FluentActions.Awaiting(() => session.ReadAsync([First], Cancel)).Should().ThrowAsync<HapProtocolException>();
    }

    [Fact]
    public async Task The_attribute_database_is_read_with_the_limits_and_permissions_of_every_characteristic()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        var reading = session.GetAccessoriesAsync(Cancel);
        accessory.Reply("HTTP/1.1 200 OK",
            """
            {"accessories":[{"aid":1,"services":[{"iid":9,"type":"0000004A-0000-1000-8000-0026BB765291","primary":true,"characteristics":[
            {"iid":10,"type":"33","format":"uint8","perms":["pr","pw","ev"],"value":1,"valid-values":[0,1]},
            {"iid":11,"type":"35","format":"float","perms":["pr"],"value":20.5,"minValue":10,"maxValue":38,"minStep":0.5,"unit":"celsius"},
            {"iid":12,"type":"23","format":"string","perms":["pr"],"value":"Hall"},
            {"iid":13,"type":"25","format":"bool","perms":["pw"],"value":null}]}]}]}
            """);

        var service = (await reading).Single().Services.Single();
        (service.Type, service.Primary).Should().Be((HapServiceType.Thermostat, true));
        service.Characteristics.Should().BeEquivalentTo(new[]
        {
            new HapCharacteristic(1, 10, "33", "uint8", true, true, true, null, null, null, null, [0, 1], HapValue.Of(1d)),
            new HapCharacteristic(1, 11, "35", "float", true, false, false, 10, 38, 0.5, "celsius", null, HapValue.Of(20.5)),
            new HapCharacteristic(1, 12, "23", "string", true, false, false, null, null, null, null, null, HapValue.Of("Hall")),
            new HapCharacteristic(1, 13, "25", "bool", false, true, false, null, null, null, null, null, HapValue.Null),
        });
    }

    [Fact]
    public async Task Subscribing_asks_for_events_in_batches()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);
        var ids = Enumerable.Range(1, 65).Select(iid => new HapCharacteristicId(1, iid)).ToList();

        var subscribing = session.SubscribeAsync(ids, Cancel);
        var first = await accessory.Requests.ReadAsync(Cancel);
        accessory.Reply("HTTP/1.1 204 No Content");
        var second = await accessory.Requests.ReadAsync(Cancel);
        accessory.Reply("HTTP/1.1 204 No Content");
        (await subscribing).Should().BeEmpty();

        Encoding.UTF8.GetString(first.Body).Should().Contain("""{"aid":1,"iid":64,"ev":true}""").And.NotContain("\"iid\":65");
        Encoding.UTF8.GetString(second.Body).Should().Be("""{"characteristics":[{"aid":1,"iid":65,"ev":true}]}""");
    }

    [Fact]
    public async Task Unpairing_names_the_controller_to_remove_and_accepts_the_confirmation()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        var removal = session.RemovePairingAsync("controller-1", Cancel);
        var request = await accessory.Requests.ReadAsync(Cancel);
        accessory.ReplyTlv(new Tlv8().Add(TlvType.State, 2));
        await removal;

        var sent = Tlv8.Decode(request.Body);
        request.Target.Should().Be("/pairings");
        (sent.GetByte(TlvType.State), sent.GetByte(TlvType.Method)).Should().Be(((byte)1, (byte)4));
        Encoding.UTF8.GetString(sent.Get(TlvType.Identifier)!).Should().Be("controller-1");
    }

    [Theory]
    [InlineData((int)HapPairingError.Backoff, "*wait before another*")]
    [InlineData((int)HapPairingError.MaxPeers, "*cannot store another pairing*")]
    [InlineData((int)HapPairingError.MaxTries, "*too many failed attempts*")]
    [InlineData((int)HapPairingError.Unavailable, "*already paired with another controller*")]
    [InlineData((int)HapPairingError.Busy, "*busy*")]
    [InlineData(42, "*error 42*")]
    public async Task A_pairing_request_the_accessory_refuses_ends_with_its_reason(int error, string message)
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        var removal = session.RemovePairingAsync("controller-1", Cancel);
        accessory.ReplyTlv(new Tlv8().Add(TlvType.State, 2).Add(TlvType.Error, (byte)error));

        (await FluentActions.Awaiting(() => removal).Should().ThrowAsync<HapPairingException>()).WithMessage(message);
    }

    [Fact]
    public async Task An_unexpected_http_status_fails_each_kind_of_request()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);
        Func<Task>[] requests =
        [
            () => session.GetAccessoriesAsync(Cancel),
            () => session.ReadAsync([First], Cancel),
            () => session.WriteAsync([new HapWrite(First, HapValue.Of(1.5))], Cancel),
        ];

        foreach (var request in requests)
        {
            accessory.Reply("HTTP/1.1 500 Internal Server Error");
            await request.Should().ThrowAsync<HapProtocolException>().WithMessage("*HTTP 500*");
        }
    }

    [Fact]
    public async Task An_event_that_cannot_be_read_ends_the_event_stream()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        accessory.Reply("EVENT/1.0 200 OK", "{}");

        (await FluentActions.Awaiting(() => session.Events.Completion).Should().ThrowAsync<HapProtocolException>())
            .WithMessage("*could not be read*");
    }

    [Fact]
    public async Task Closing_the_session_fails_the_request_in_flight_and_the_one_waiting_behind_it()
    {
        await using var accessory = new ScriptedAccessory();
        var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);
        var inFlight = session.ReadAsync([First], Cancel);
        await accessory.Requests.ReadAsync(Cancel);
        var waiting = session.ReadAsync([Second], Cancel);

        await session.DisposeAsync();

        await FluentActions.Awaiting(() => inFlight).Should().ThrowAsync<HapProtocolException>();
        await FluentActions.Awaiting(() => waiting).Should().ThrowAsync<HapProtocolException>();
    }

    [Fact]
    public async Task Cancelling_after_the_keys_were_sent_still_ends_with_the_pairing_the_accessory_holds()
    {
        using var dialog = new CancellationTokenSource();
        await using var accessory = new ScriptedAccessory { KeysReceived = dialog.Cancel };

        var pairing = await connector.PairAsync(accessory.Endpoint, ScriptedAccessory.SetupCode, "controller-2", Keep, dialog.Token);

        dialog.IsCancellationRequested.Should().BeTrue();
        pairing.IsConfirmed.Should().BeTrue();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, pairing, Cancel);
    }

    [Fact]
    public async Task A_lost_confirmation_leaves_a_kept_key_that_can_still_withdraw_the_pairing()
    {
        await using var accessory = new ScriptedAccessory { KeyAnswer = KeyAnswer.HangUp };

        var act = () => connector.PairAsync(accessory.Endpoint, ScriptedAccessory.SetupCode, "controller-2", Keep, Cancel);

        await act.Should().ThrowAsync<HapPairingUnconfirmedException>();
        var unconfirmed = kept.Should().ContainSingle().Subject;
        unconfirmed.IsConfirmed.Should().BeFalse();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, unconfirmed, Cancel);
        var removal = session.RemovePairingAsync(unconfirmed.ControllerPairingId, Cancel);
        (await accessory.Requests.ReadAsync(Cancel)).Target.Should().Be("/pairings");
        accessory.ReplyTlv(new Tlv8().Add(TlvType.State, 2));
        await removal;
    }

    [Fact]
    public async Task A_key_that_cannot_be_kept_is_never_sent()
    {
        await using var accessory = new ScriptedAccessory();

        var act = () => connector.PairAsync(accessory.Endpoint, ScriptedAccessory.SetupCode, "controller-2",
            _ => Task.FromException(new IOException("disk full")), Cancel);

        await act.Should().ThrowAsync<IOException>();
        accessory.ReceivedKeys.Should().Be(0);
    }

    [Fact]
    public async Task A_write_cut_off_before_its_answer_says_that_it_may_have_been_executed()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        var write = session.WriteAsync([new HapWrite(First, HapValue.Of(true))], Cancel);
        await accessory.Requests.ReadAsync(Cancel);
        accessory.HangUp();

        (await FluentActions.Awaiting(() => write).Should().ThrowAsync<TimeoutException>()).WithMessage("*may have been executed*");
    }

    [Fact]
    public async Task A_write_that_is_not_answered_says_so_and_the_event_stream_names_the_timeout()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await new HapConnector(TimeSpan.FromSeconds(2)).ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        var write = () => session.WriteAsync([new HapWrite(First, HapValue.Of(true))], Cancel);

        (await write.Should().ThrowAsync<TimeoutException>()).WithMessage("*may have been executed*");
        (await FluentActions.Awaiting(() => session.Events.Completion).Should().ThrowAsync<HapProtocolException>())
            .WithMessage("*did not answer PUT /characteristics*");
    }

    [Fact]
    public async Task A_write_on_a_closed_session_does_not_claim_that_it_may_have_run()
    {
        await using var accessory = new ScriptedAccessory();
        var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);
        await session.DisposeAsync();

        await FluentActions.Awaiting(() => session.WriteAsync([new HapWrite(First, HapValue.Of(true))], Cancel))
            .Should().ThrowAsync<HapProtocolException>();
    }

    [Fact]
    public async Task A_refused_subscription_is_returned_and_the_others_stand()
    {
        await using var accessory = new ScriptedAccessory();
        await using var session = await connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        var subscribing = session.SubscribeAsync([First, Second], Cancel);
        accessory.Reply("HTTP/1.1 207 Multi-Status", Values("""{"aid":1,"iid":10,"status":0}""", """{"aid":1,"iid":11,"status":-70402}"""));

        (await subscribing).Should().Equal(new Dictionary<HapCharacteristicId, int> { [Second] = -70402 });
    }

    [Fact]
    public async Task The_identifier_the_accessory_announces_is_kept_with_the_unconfirmed_key()
    {
        await using var accessory = new ScriptedAccessory();

        await connector.PairAsync(accessory.Endpoint with { AnnouncedId = "aa:bb:cc:dd:ee:ff" }, ScriptedAccessory.SetupCode, "controller-2", Keep, Cancel);

        kept.Should().ContainSingle().Which.Should().Match<HapPairing>(key => !key.IsConfirmed && key.AccessoryPairingId == "aa:bb:cc:dd:ee:ff");
    }
}
