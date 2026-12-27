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

    private static string Values(params string[] items) => $"{{\"characteristics\":[{string.Join(',', items)}]}}";

    [Fact]
    public async Task The_keys_from_pair_setup_open_a_session_with_the_same_accessory()
    {
        await using var accessory = new ScriptedAccessory();

        var pairing = await connector.PairAsync(accessory.Endpoint, ScriptedAccessory.SetupCode, "controller-2", Cancel);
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

        await connector.PairAsync(accessory.Endpoint with { HasAuthenticationCoprocessor = coprocessor }, ScriptedAccessory.SetupCode, "controller-2", Cancel);

        accessory.SetupMethod.Should().Be(method);
    }

    [Fact]
    public async Task An_accessory_that_does_not_know_the_setup_code_is_not_paired()
    {
        await using var accessory = new ScriptedAccessory(Forgery.ServerProof);

        var act = () => connector.PairAsync(accessory.Endpoint, ScriptedAccessory.SetupCode, "controller-2", Cancel);

        (await act.Should().ThrowAsync<HapProtocolException>()).WithMessage("*could not prove that it knows the setup code*");
    }

    [Fact]
    public async Task An_accessory_whose_long_term_key_is_not_signed_by_itself_is_not_paired()
    {
        await using var accessory = new ScriptedAccessory(Forgery.SetupSignature);

        var act = () => connector.PairAsync(accessory.Endpoint, ScriptedAccessory.SetupCode, "controller-2", Cancel);

        (await act.Should().ThrowAsync<HapProtocolException>()).WithMessage("*signature is invalid*");
    }

    [Theory]
    [InlineData((int)Forgery.VerifySignature, "*could not prove its identity*")]
    [InlineData((int)Forgery.Identity, "*different accessory answered*")]
    public async Task A_session_is_refused_when_another_device_answers_for_the_paired_accessory(int forgery, string message)
    {
        await using var accessory = new ScriptedAccessory((Forgery)forgery);

        var act = () => connector.ConnectAsync(accessory.Endpoint, accessory.Pairing, Cancel);

        (await act.Should().ThrowAsync<HapPairingException>()).WithMessage(message).Which.Error.Should().Be(HapPairingError.Authentication);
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
}
