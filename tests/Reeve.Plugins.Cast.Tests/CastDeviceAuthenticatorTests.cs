using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AwesomeAssertions;
using Google.Protobuf;
using Reeve.Plugins.Cast.Protocol;
using HashAlgorithm = Reeve.Plugins.Cast.Protocol.HashAlgorithm;
using Xunit;

namespace Reeve.Plugins.Cast.Tests;

public sealed class CastDeviceAuthenticatorTests
{
    private static readonly CastTestPki Pki = CastTestPki.Default;

    [Fact]
    public void ResponseSignedByACertifiedDeviceOverThisSession_IsVerified()
    {
        using var tls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2));
        var nonce = CastDeviceAuthenticator.NewNonce();

        var result = Pki.Authenticator().Verify(Pki.Respond(nonce, tls), nonce, tls);

        result.Should().BeOfType<CastDeviceAuthResult.Verified>()
            .Which.DeviceSubject.Should().Be("CN=test-cast-device");
    }

    [Fact]
    public void ResponseWithoutAnEchoedNonce_IsVerifiedOverTheTlsCertificateAlone()
    {
        using var tls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2));

        var result = Pki.Authenticator().Verify(Pki.Respond([], tls), CastDeviceAuthenticator.NewNonce(), tls);

        result.Should().BeOfType<CastDeviceAuthResult.Verified>();
    }

    [Fact]
    public void ChainAndSignatureUsingSha1_AreVerified()
    {
        var sha1Pki = new CastTestPki(HashAlgorithmName.SHA1);
        using var tls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2));
        var nonce = CastDeviceAuthenticator.NewNonce();

        var result = sha1Pki.Authenticator().Verify(sha1Pki.Respond(nonce, tls, HashAlgorithm.Sha1), nonce, tls);

        result.Should().BeOfType<CastDeviceAuthResult.Verified>();
    }

    [Fact]
    public void ResponseSignedOverAnotherTlsSession_IsRejected()
    {
        using var attackerTls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2));
        using var genuineTls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2));
        var nonce = CastDeviceAuthenticator.NewNonce();

        var result = Pki.Authenticator().Verify(Pki.Respond(nonce, genuineTls), nonce, attackerTls);

        result.Should().BeOfType<CastDeviceAuthResult.Rejected>()
            .Which.Reason.Should().Contain("signature");
    }

    [Fact]
    public void ResponseToAnotherChallenge_IsRejected()
    {
        using var tls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2));

        var result = Pki.Authenticator().Verify(
            Pki.Respond(CastDeviceAuthenticator.NewNonce(), tls), CastDeviceAuthenticator.NewNonce(), tls);

        result.Should().BeOfType<CastDeviceAuthResult.Rejected>()
            .Which.Reason.Should().Contain("different challenge");
    }

    [Fact]
    public void DeviceCertificateFromAnUntrustedRoot_IsRejected()
    {
        var otherPki = new CastTestPki(HashAlgorithmName.SHA256);
        using var tls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2));
        var nonce = CastDeviceAuthenticator.NewNonce();

        var result = Pki.Authenticator().Verify(otherPki.Respond(nonce, tls), nonce, tls);

        result.Should().BeOfType<CastDeviceAuthResult.Rejected>()
            .Which.Reason.Should().Contain("does not chain");
    }

    [Fact]
    public void GoogleRoots_DoNotTrustATestDevice()
    {
        using var tls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2));
        var nonce = CastDeviceAuthenticator.NewNonce();

        var result = CastDeviceAuthenticator.Google.Verify(Pki.Respond(nonce, tls), nonce, tls);

        result.Should().BeOfType<CastDeviceAuthResult.Rejected>()
            .Which.Reason.Should().Contain("does not chain");
    }

    [Fact]
    public void TlsCertificateIssuedLongAgo_ThatExpiresWithinFourDays_IsVerified()
    {
        using var tls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2), issuedAgo: TimeSpan.FromDays(10));
        var nonce = CastDeviceAuthenticator.NewNonce();

        var result = Pki.Authenticator().Verify(Pki.Respond(nonce, tls), nonce, tls);

        result.Should().BeOfType<CastDeviceAuthResult.Verified>();
    }

    [Fact]
    public void LongLivedTlsCertificate_IsRejected()
    {
        using var tls = CastTestPki.TlsCertificate(TimeSpan.FromDays(30));
        var nonce = CastDeviceAuthenticator.NewNonce();

        var result = Pki.Authenticator().Verify(Pki.Respond(nonce, tls), nonce, tls);

        result.Should().BeOfType<CastDeviceAuthResult.Rejected>()
            .Which.Reason.Should().Contain("TLS certificate");
    }

    [Theory]
    [InlineData(X509KeyUsageFlags.KeyEncipherment, 2048, "not allowed to sign")]
    [InlineData(X509KeyUsageFlags.DigitalSignature, 1024, "at least 2048 bits")]
    public void DeviceCertificateUnfitToSign_IsRejected(X509KeyUsageFlags usage, int keyBits, string reason)
    {
        var weakPki = new CastTestPki(HashAlgorithmName.SHA256, usage, keyBits);
        using var tls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2));
        var nonce = CastDeviceAuthenticator.NewNonce();

        var result = weakPki.Authenticator().Verify(weakPki.Respond(nonce, tls), nonce, tls);

        result.Should().BeOfType<CastDeviceAuthResult.Rejected>().Which.Reason.Should().Contain(reason);
    }

    [Fact]
    public void ErrorReply_IsRejected()
    {
        using var tls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2));
        var reply = new DeviceAuthMessage { Error = new AuthError { ErrorType = AuthError.Types.ErrorType.NoTls } };

        var result = Pki.Authenticator().Verify(reply, CastDeviceAuthenticator.NewNonce(), tls);

        result.Should().BeOfType<CastDeviceAuthResult.Rejected>()
            .Which.Reason.Should().Contain("NoTls");
    }

    [Fact]
    public void UnreadableDeviceCertificate_IsRejected()
    {
        using var tls = CastTestPki.TlsCertificate(TimeSpan.FromDays(2));
        var nonce = CastDeviceAuthenticator.NewNonce();
        var reply = Pki.Respond(nonce, tls);
        reply.Response.ClientAuthCertificate = ByteString.CopyFrom(0x30, 0x03, 0x01);

        var result = Pki.Authenticator().Verify(reply, nonce, tls);

        result.Should().BeOfType<CastDeviceAuthResult.Rejected>()
            .Which.Reason.Should().Contain("cannot be read");
    }
}
