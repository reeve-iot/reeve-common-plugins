using System.Text;
using AppleTvControlLibrary.Auth;
using AppleTvControlLibrary.Connection;
using AppleTvControlLibrary.Protocol;
using AppleTvControlLibrary.Tlv8;

namespace Reeve.Plugins.AppleTv.Links;

internal static class CompanionHandshake
{
    private const string DataKey = "_pd";
    private const string PairingTypeKey = "_pwTy";
    private const string AuthenticationTypeKey = "_auTy";

    public static async Task VerifyAsync(CompanionChannel channel, HapCredentials credentials, CancellationToken cancellationToken)
    {
        var srp = new SrpAuthHandler();
        var (_, publicKey) = srp.Initialize();
        var challenge = await ExchangeAsync(channel, FrameType.PV_Start,
            new Dictionary<string, object?> { [AuthenticationTypeKey] = 4 },
            [new((int)TlvValue.SeqNo, [1]), new((int)TlvValue.PublicKey, publicKey)], 2, cancellationToken).ConfigureAwait(false);

        var proof = Prove(srp, credentials, challenge);
        await ExchangeAsync(channel, FrameType.PV_Next, [],
            [new((int)TlvValue.SeqNo, [3]), new((int)TlvValue.EncryptedData, proof)], 4, cancellationToken).ConfigureAwait(false);

        var (output, input) = srp.Verify2(CompanionProtocol.SRP_SALT, CompanionProtocol.SRP_OUTPUT_INFO, CompanionProtocol.SRP_INPUT_INFO);
        channel.Connection.EnableEncryption(output, input);
    }

    private static byte[] Prove(SrpAuthHandler srp, HapCredentials credentials, Dictionary<int, byte[]> challenge)
    {
        try
        {
            return srp.Verify1(credentials, Field(challenge, TlvValue.PublicKey), Field(challenge, TlvValue.EncryptedData));
        }
        catch (AuthenticationException ex)
        {
            throw new AppleTvIdentityException(ex);
        }
    }

    public static Task<Dictionary<int, byte[]>> StartPairingAsync(CompanionChannel channel, CancellationToken cancellationToken) =>
        SetupAsync(channel, FrameType.PS_Start, [new((int)TlvValue.Method, [0]), new((int)TlvValue.SeqNo, [1])], 2, cancellationToken);

    public static async Task<HapCredentials> FinishPairingAsync(
        CompanionChannel channel, Dictionary<int, byte[]> challenge, int pin, string controllerName, CancellationToken cancellationToken)
    {
        var srp = new SrpAuthHandler();
        srp.Initialize();
        srp.Step1(pin);
        var (publicKey, proof) = srp.Step2(Field(challenge, TlvValue.PublicKey), Field(challenge, TlvValue.Salt));
        var answer = await SetupAsync(channel, FrameType.PS_Next,
            [new((int)TlvValue.SeqNo, [3]), new((int)TlvValue.PublicKey, publicKey), new((int)TlvValue.Proof, proof)],
            4, cancellationToken).ConfigureAwait(false);
        srp.VerifyServerProof(Field(answer, TlvValue.Proof));

        var identity = await SetupAsync(channel, FrameType.PS_Next,
            [new((int)TlvValue.SeqNo, [5]), new((int)TlvValue.EncryptedData, srp.Step3(controllerName))],
            6, cancellationToken).ConfigureAwait(false);
        return srp.Step4(Field(identity, TlvValue.EncryptedData));
    }

    public static string DeviceIdOf(HapCredentials credentials) => Encoding.UTF8.GetString(credentials.AtvId);

    private static Task<Dictionary<int, byte[]>> SetupAsync(
        CompanionChannel channel, FrameType frame, KeyValuePair<int, byte[]>[] fields, byte expectedState, CancellationToken cancellationToken) =>
        ExchangeAsync(channel, frame, new Dictionary<string, object?> { [PairingTypeKey] = 1 }, fields, expectedState, cancellationToken);

    private static async Task<Dictionary<int, byte[]>> ExchangeAsync(
        CompanionChannel channel, FrameType frame, Dictionary<string, object?> message, KeyValuePair<int, byte[]>[] fields,
        byte expectedState, CancellationToken cancellationToken)
    {
        message[DataKey] = Tlv8.WriteTlv(fields);
        var response = await channel.Protocol.ExchangeAuthAsync(frame, message, cancellationToken).ConfigureAwait(false);
        if (response.GetValueOrDefault(DataKey) is not byte[] payload)
            throw new ProtocolException("The Apple TV answered the handshake without data.");
        var answer = Tlv8.ReadTlv(payload);
        Tlv8.ValidatePairingResponse(answer, expectedState);
        return answer;
    }

    private static byte[] Field(Dictionary<int, byte[]> answer, TlvValue field) =>
        answer.TryGetValue((int)field, out var value)
            ? value
            : throw new ProtocolException($"The Apple TV answered the handshake without its {field}.");
}
