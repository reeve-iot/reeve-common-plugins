using System.Text;

namespace Reeve.Plugins.HomeKitController.Protocol;

internal static class HapPairingProtocol
{
    private const string SrpIdentity = "Pair-Setup";
    private const byte MethodPairSetup = 0;
    private const byte MethodPairSetupWithAuthentication = 1;
    private const byte MethodRemovePairing = 4;

    public static async Task<HapPairing> PairSetupAsync(
        HapConnection connection, HapEndpoint endpoint, string setupCode, string controllerPairingId,
        Func<HapPairing, Task> keepUnconfirmed, CancellationToken cancellationToken)
    {
        var host = endpoint.Host;
        var method = endpoint.HasAuthenticationCoprocessor ? MethodPairSetupWithAuthentication : MethodPairSetup;
        var start = await ExchangeAsync(connection, host, "/pair-setup",
            new Tlv8().Add(TlvType.State, 1).Add(TlvType.Method, method), 2, cancellationToken).ConfigureAwait(false);

        var srp = new HapSrpClient(SrpIdentity, setupCode);
        var proof = srp.ComputeProof(start.Require(TlvType.Salt, "salt"), start.Require(TlvType.PublicKey, "SRP public key"));

        var verify = await ExchangeAsync(connection, host, "/pair-setup",
            new Tlv8().Add(TlvType.State, 3).Add(TlvType.PublicKey, srp.PublicKey).Add(TlvType.Proof, proof), 4, cancellationToken).ConfigureAwait(false);
        if (!srp.VerifyServerProof(verify.Require(TlvType.Proof, "proof")))
        {
            throw new HapProtocolException("The accessory could not prove that it knows the setup code; pairing was abandoned.");
        }

        var (privateKey, publicKey) = HapCrypto.GenerateSigningKey();
        var unconfirmed = HapPairing.Unconfirmed(endpoint.AnnouncedId, controllerPairingId, privateKey, publicKey);
        cancellationToken.ThrowIfCancellationRequested();
        await keepUnconfirmed(unconfirmed).ConfigureAwait(false);
        try
        {
            return await ExchangeKeysAsync(connection, host, srp, unconfirmed).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not HapPairingException)
        {
            throw new HapPairingUnconfirmedException(ex.Message, ex);
        }
    }

    private static async Task<HapPairing> ExchangeKeysAsync(HapConnection connection, string host, HapSrpClient srp, HapPairing unconfirmed)
    {
        var controllerId = Encoding.UTF8.GetBytes(unconfirmed.ControllerPairingId);
        var publicKey = unconfirmed.ControllerPublicKey;
        var controllerInfo = HapCrypto.Concat(
            HapCrypto.DeriveKey(srp.SessionKey, "Pair-Setup-Controller-Sign-Salt", "Pair-Setup-Controller-Sign-Info"),
            controllerId,
            publicKey);
        var exchangeKey = HapCrypto.DeriveKey(srp.SessionKey, "Pair-Setup-Encrypt-Salt", "Pair-Setup-Encrypt-Info");
        var inner = new Tlv8()
            .Add(TlvType.Identifier, controllerId)
            .Add(TlvType.PublicKey, publicKey)
            .Add(TlvType.Signature, HapCrypto.Sign(unconfirmed.ControllerPrivateKey, controllerInfo));

        var exchange = await ExchangeAsync(connection, host, "/pair-setup",
            new Tlv8().Add(TlvType.State, 5).Add(TlvType.EncryptedData, HapCrypto.Seal(exchangeKey, "PS-Msg05", inner.Encode())),
            6, CancellationToken.None).ConfigureAwait(false);

        var accessory = Tlv8.Decode(HapCrypto.Open(exchangeKey, "PS-Msg06", exchange.Require(TlvType.EncryptedData, "encrypted data")));
        var accessoryId = accessory.Require(TlvType.Identifier, "identifier");
        var accessoryKey = accessory.Require(TlvType.PublicKey, "long-term public key");
        var accessoryInfo = HapCrypto.Concat(
            HapCrypto.DeriveKey(srp.SessionKey, "Pair-Setup-Accessory-Sign-Salt", "Pair-Setup-Accessory-Sign-Info"),
            accessoryId,
            accessoryKey);
        if (!HapCrypto.Verify(accessoryKey, accessoryInfo, accessory.Require(TlvType.Signature, "signature")))
        {
            throw new HapProtocolException("The accessory's long-term key signature is invalid; pairing was abandoned.");
        }

        return unconfirmed with { AccessoryPairingId = Encoding.UTF8.GetString(accessoryId), AccessoryPublicKey = accessoryKey };
    }

    public static async Task PairVerifyAsync(HapConnection connection, string host, HapPairing pairing, CancellationToken cancellationToken)
    {
        var (sessionPrivate, sessionPublic) = HapCrypto.GenerateExchangeKey();
        var start = await ExchangeAsync(connection, host, "/pair-verify",
            new Tlv8().Add(TlvType.State, 1).Add(TlvType.PublicKey, sessionPublic), 2, cancellationToken).ConfigureAwait(false);

        var accessorySessionPublic = start.Require(TlvType.PublicKey, "session public key");
        var shared = HapCrypto.Agree(sessionPrivate, accessorySessionPublic);
        var verifyKey = HapCrypto.DeriveKey(shared, "Pair-Verify-Encrypt-Salt", "Pair-Verify-Encrypt-Info");
        var accessory = Tlv8.Decode(HapCrypto.Open(verifyKey, "PV-Msg02", start.Require(TlvType.EncryptedData, "encrypted data")));

        var accessoryId = accessory.Require(TlvType.Identifier, "identifier");
        RequireExpectedIdentifier(host, pairing, accessoryId);
        if (pairing.IsConfirmed)
        {
            RequirePairedKey(pairing, accessory, HapCrypto.Concat(accessorySessionPublic, accessoryId, sessionPublic));
        }

        var controllerId = Encoding.UTF8.GetBytes(pairing.ControllerPairingId);
        var controllerInfo = HapCrypto.Concat(sessionPublic, controllerId, accessorySessionPublic);
        var inner = new Tlv8()
            .Add(TlvType.Identifier, controllerId)
            .Add(TlvType.Signature, HapCrypto.Sign(pairing.ControllerPrivateKey, controllerInfo));

        try
        {
            await ExchangeAsync(connection, host, "/pair-verify",
                new Tlv8().Add(TlvType.State, 3).Add(TlvType.EncryptedData, HapCrypto.Seal(verifyKey, "PV-Msg03", inner.Encode())),
                4, cancellationToken).ConfigureAwait(false);
        }
        catch (HapPairingException ex) when (
            ex.Error == HapPairingError.Authentication && (pairing.IsConfirmed || pairing.AccessoryPairingId.Length > 0))
        {
            throw new HapPairingNotHeldException("The accessory does not hold the pairing.", ex);
        }

        connection.StartSecure(
            HapCrypto.DeriveKey(shared, "Control-Salt", "Control-Write-Encryption-Key"),
            HapCrypto.DeriveKey(shared, "Control-Salt", "Control-Read-Encryption-Key"));
    }

    private static void RequireExpectedIdentifier(string host, HapPairing pairing, byte[] accessoryId)
    {
        if (pairing.AccessoryPairingId.Length > 0
            && !string.Equals(Encoding.UTF8.GetString(accessoryId), pairing.AccessoryPairingId, StringComparison.OrdinalIgnoreCase))
        {
            throw new HapOtherAccessoryException(
                $"Another accessory than the paired one answers at {host}. Correct the accessory address and keep the pairing: " +
                "the paired accessory still needs its keys.");
        }
    }

    private static void RequirePairedKey(HapPairing pairing, Tlv8 accessory, byte[] accessoryInfo)
    {
        if (!HapCrypto.Verify(pairing.AccessoryPublicKey, accessoryInfo, accessory.Require(TlvType.Signature, "signature")))
        {
            throw new HapPairingException(HapPairingError.Authentication,
                "The accessory could not prove its identity with the key stored at pairing.");
        }
    }

    public static async Task RemovePairingAsync(HapConnection connection, string controllerPairingId, CancellationToken cancellationToken)
    {
        var request = new Tlv8()
            .Add(TlvType.State, 1)
            .Add(TlvType.Method, MethodRemovePairing)
            .Add(TlvType.Identifier, Encoding.UTF8.GetBytes(controllerPairingId));
        var response = await connection.SendAsync("POST", "/pairings", HapHttp.PairingContentType, request.Encode(), cancellationToken)
            .ConfigureAwait(false);
        CheckReply(Tlv8.Decode(response.Body), 2);
    }

    private static async Task<Tlv8> ExchangeAsync(
        HapConnection connection, string host, string path, Tlv8 request, byte expectedState, CancellationToken cancellationToken)
    {
        var response = await connection.ExchangePlainAsync(
            HapHttp.BuildRequest("POST", path, host, HapHttp.PairingContentType, request.Encode()), cancellationToken).ConfigureAwait(false);
        var reply = Tlv8.Decode(response.Body);
        CheckReply(reply, expectedState);
        return reply;
    }

    private static void CheckReply(Tlv8 reply, byte expectedState)
    {
        if (reply.GetByte(TlvType.Error) is { } error)
        {
            throw new HapPairingException((HapPairingError)error, DescribeError((HapPairingError)error));
        }

        if (reply.GetByte(TlvType.State) != expectedState)
        {
            throw new HapProtocolException($"The accessory answered out of sequence (expected pairing step {expectedState}).");
        }
    }

    private static string DescribeError(HapPairingError error) => error switch
    {
        HapPairingError.Authentication => "The accessory rejected the setup code or the stored pairing.",
        HapPairingError.Backoff => "The accessory asks to wait before another pairing attempt.",
        HapPairingError.MaxPeers => "The accessory cannot store another pairing.",
        HapPairingError.MaxTries => "The accessory has blocked pairing after too many failed attempts; restart or reset it.",
        HapPairingError.Unavailable => "The accessory is already paired with another controller; remove that pairing or reset the accessory.",
        HapPairingError.Busy => "The accessory is busy with another pairing attempt; try again in a moment.",
        _ => $"The accessory refused the pairing request (error {(int)error}).",
    };
}
