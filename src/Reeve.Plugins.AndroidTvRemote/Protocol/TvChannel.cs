using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;

namespace Reeve.Plugins.AndroidTvRemote.Protocol;

internal sealed record TvPorts(int Remote, int Pairing)
{
    public static readonly TvPorts Default = new(6466, 6467);
}

internal sealed class TvChannel : IAsyncDisposable
{
    private const int LongestMessage = 256 * 1024;

    private readonly TcpClient client;
    private readonly Stream tls;
    private readonly SemaphoreSlim writing = new(1, 1);
    private bool heard;

    private TvChannel(TcpClient client, Stream tls, X509Certificate2 tvCertificate)
    {
        this.client = client;
        this.tls = tls;
        TvCertificate = tvCertificate;
    }

    public X509Certificate2 TvCertificate { get; }

    public static async Task<TvChannel> OpenAsync(
        string host, int port, X509Certificate2 clientCertificate, string? expectedFingerprint, TimeSpan timeout, TimeProvider clock,
        CancellationToken cancellationToken, Func<Stream, Stream>? over = null)
    {
        using var limit = new CancellationTokenSource(timeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        X509Certificate2? told = null;
        TcpClient? client = null;
        SslStream? tls = null;
        try
        {
            client = new TcpClient { NoDelay = true };
            await client.ConnectAsync(host, port, linked.Token).ConfigureAwait(false);
            tls = new SslStream(client.GetStream());
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
            {
                TargetHost = host,
                AllowTlsResume = false,
                ClientCertificateContext = SslStreamCertificateContext.Create(clientCertificate, null, offline: true),
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                {
                    told = certificate is null ? null : X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
                    return told is not null && (expectedFingerprint is null || TvIdentity.FingerprintOf(told) == expectedFingerprint);
                },
            }, linked.Token).ConfigureAwait(false);
            return new TvChannel(client, over?.Invoke(tls) ?? tls, told!);
        }
        catch (Exception ex)
        {
            if (tls is not null) await tls.DisposeAsync().ConfigureAwait(false);
            client?.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            if (Explain(ex, host, port, told, expectedFingerprint) is { } explained) throw explained;
            throw;
        }
    }

    private static Exception? Explain(Exception ex, string host, int port, X509Certificate2? told, string? expected)
    {
        if (told is not null && expected is not null && TvIdentity.FingerprintOf(told) != expected)
            return new OtherTvException(
                $"The device at {host} is not the TV this instance is paired with. Give the TV its address back in the router. " +
                "When the TV was reset or replaced, edit the instance and pair it again.");
        return ex switch
        {
            AuthenticationException when told is not null && expected is not null => Forgot(host, ex),
            AuthenticationException => new TvUnreachableException(
                $"The device at {host} answers on port {port}, but not like an Android TV or Google TV. Check the address.", ex),
            SocketException or IOException or OperationCanceledException => new TvUnreachableException(
                $"The TV at {host} does not answer on port {port}. That is normal while it is off. Otherwise check its address and network.", ex),
            _ => null,
        };
    }

    private static TvForgotReeveException Forgot(string host, Exception ex) =>
        new($"The TV at {host} does not accept Reeve any more, so it has to be paired again.", ex);

    public async Task SendAsync(IMessage message, CancellationToken cancellationToken)
    {
        using var bytes = new MemoryStream();
        message.WriteDelimitedTo(bytes);
        await writing.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await tls.WriteAsync(bytes.GetBuffer().AsMemory(0, (int)bytes.Length), cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new TvLinkLostException("The connection to the TV broke.", ex);
        }
        finally
        {
            writing.Release();
        }
    }

    public async Task<T> ReceiveAsync<T>(MessageParser<T> parser, string host, CancellationToken cancellationToken) where T : IMessage<T>
    {
        try
        {
            var body = new byte[await ReceiveLengthAsync(cancellationToken).ConfigureAwait(false)];
            await tls.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
            heard = true;
            return parser.ParseFrom(body);
        }
        catch (InvalidProtocolBufferException ex)
        {
            throw new TvLinkLostException("The TV sent a damaged message.", ex);
        }
        catch (IOException ex) when (!heard && IsTlsAlert(ex))
        {
            throw Forgot(host, ex);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            throw new TvLinkLostException("The TV closed the connection.", ex);
        }
    }

    private static bool IsTlsAlert(IOException ex) => ex is not EndOfStreamException && ex.InnerException is not (null or SocketException or ObjectDisposedException);

    private async Task<int> ReceiveLengthAsync(CancellationToken cancellationToken)
    {
        var length = 0;
        var one = new byte[1];
        for (var shift = 0; shift < 28; shift += 7)
        {
            await tls.ReadExactlyAsync(one, cancellationToken).ConfigureAwait(false);
            length |= (one[0] & 0x7F) << shift;
            if (one[0] < 0x80) return length <= LongestMessage ? length : throw TooLong();
        }

        throw TooLong();
    }

    private static TvLinkLostException TooLong() => new("The TV sent a damaged message.");

    public async ValueTask DisposeAsync()
    {
        await tls.DisposeAsync().AsTask().ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        client.Dispose();
    }
}
