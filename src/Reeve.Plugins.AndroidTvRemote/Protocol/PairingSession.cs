using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Reeve.Plugins.AndroidTvRemote.Protocol.Pairing;

namespace Reeve.Plugins.AndroidTvRemote.Protocol;

internal sealed class PairingSession : IAsyncDisposable
{
    public const int CodeLength = 6;

    private const uint ProtocolVersion = 2;
    private const uint StatusOk = 200;
    private const uint Hexadecimal = 3;
    private const uint ClientEntersTheCode = 1;
    private const string ServiceName = "atvremote";
    private const string ClientName = "Reeve";

    private readonly TvChannel channel;
    private readonly string host;
    private readonly byte[] keys;
    private readonly TimeProvider clock;
    private readonly TimeSpan answerTimeout;

    private PairingSession(TvChannel channel, string host, string certificate, byte[] keys, TvLinkTimes times, TimeProvider clock)
    {
        this.channel = channel;
        this.host = host;
        this.keys = keys;
        this.clock = clock;
        answerTimeout = times.Answer;
        Certificate = certificate;
    }

    public string Certificate { get; }

    public static async Task<PairingSession> ShowCodeAsync(
        string host, TvPorts ports, TvLinkTimes times, TimeProvider clock, CancellationToken cancellationToken)
    {
        var certificate = ClientCertificate.Create();
        using var client = ClientCertificate.TryRead(certificate)!;
        var channel = await TvChannel.OpenAsync(host, ports.Pairing, client, null, times.Connect, clock, cancellationToken).ConfigureAwait(false);
        try
        {
            var session = new PairingSession(channel, host, certificate, [.. PublicKeyOf(client, host), .. PublicKeyOf(channel.TvCertificate, host)], times, clock);
            await session.AskForCodeAsync(cancellationToken).ConfigureAwait(false);
            return session;
        }
        catch (Exception ex)
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (ex is TvLinkLostException)
                throw new TvUnreachableException($"The TV at {host} does not start the pairing. Wake it, close a pairing it still shows, and try again. {ex.Message}", ex);
            throw;
        }
    }

    public bool Matches(string code) => ProofOf(code)[0] == Convert.FromHexString(code)[0];

    public async Task FinishAsync(string code, CancellationToken cancellationToken)
    {
        var proof = new Proof { Digest = ByteString.CopyFrom(ProofOf(code)) };
        await ExchangeAsync(new PairingMessage { Proof = proof }, answer => answer.ProofAnswer is not null, cancellationToken).ConfigureAwait(false);
    }

    private byte[] ProofOf(string code) => SHA256.HashData([.. keys, .. Convert.FromHexString(code).AsSpan(1)]);

    private async Task AskForCodeAsync(CancellationToken cancellationToken)
    {
        var format = new CodeFormat { Kind = Hexadecimal, Length = CodeLength };
        await ExchangeAsync(
            new PairingMessage { Introduction = new Introduction { Service = ServiceName, Client = ClientName } },
            answer => answer.IntroductionAnswer is not null, cancellationToken).ConfigureAwait(false);
        await ExchangeAsync(
            new PairingMessage { Offer = new CodeOffer { Entered = { format }, Role = ClientEntersTheCode } },
            answer => answer.Offer is not null, cancellationToken).ConfigureAwait(false);
        await ExchangeAsync(
            new PairingMessage { Choice = new CodeChoice { Format = format, ClientRole = ClientEntersTheCode } },
            answer => answer.ChoiceAnswer is not null, cancellationToken).ConfigureAwait(false);
    }

    private async Task ExchangeAsync(PairingMessage message, Func<PairingMessage, bool> isExpected, CancellationToken cancellationToken)
    {
        message.Version = ProtocolVersion;
        message.Status = StatusOk;
        using var limit = new CancellationTokenSource(answerTimeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        PairingMessage answer;
        try
        {
            await channel.SendAsync(message, linked.Token).ConfigureAwait(false);
            answer = await channel.ReceiveAsync(PairingMessage.Parser, host, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TvLinkLostException("The TV did not answer in time.", ex);
        }

        if (answer.Status != StatusOk) throw new TvLinkLostException($"The TV refused the pairing with status {answer.Status}.");
        if (!isExpected(answer)) throw new TvLinkLostException("The TV answered the pairing with an unexpected message.");
    }

    private static byte[] PublicKeyOf(X509Certificate2 certificate, string host)
    {
        using var rsa = certificate.GetRSAPublicKey() ?? throw new TvUnreachableException(
            $"The TV at {host} proves its identity with a key that is not RSA, which this plugin does not know.");
        var key = rsa.ExportParameters(includePrivateParameters: false);
        return [.. key.Modulus!, .. key.Exponent!];
    }

    public ValueTask DisposeAsync() => channel.DisposeAsync();
}
