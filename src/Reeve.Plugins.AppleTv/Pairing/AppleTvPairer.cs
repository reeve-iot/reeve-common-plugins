using System.Net.Sockets;
using AppleTvControlLibrary.Auth;
using AppleTvControlLibrary.Mrp.AirPlay.Auth;
using AppleTvControlLibrary.Mrp.AirPlay.Http;
using AppleTvControlLibrary.Protocol;
using Reeve.Plugins.AppleTv.Links;

namespace Reeve.Plugins.AppleTv.Pairing;

internal sealed class AppleTvPairer : IAppleTvPairer
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);

    public Task<(int Port, string Name)> FindAsync(string host, CancellationToken cancellationToken) =>
        AppleTvConnector.FindAsync(host, cancellationToken);

    public async Task<IPinPairing> StartCompanionAsync(string host, int port, CancellationToken cancellationToken)
    {
        var channel = await CompanionChannel.OpenAsync(host, port, ConnectTimeout, cancellationToken).ConfigureAwait(false);
        return await ShowPinAsync(channel, host, port, cancellationToken).ConfigureAwait(false);
    }

    internal static async Task<IPinPairing> ShowPinAsync(CompanionChannel channel, string host, int port, CancellationToken cancellationToken)
    {
        try
        {
            var challenge = await CompanionHandshake.StartPairingAsync(channel, cancellationToken).ConfigureAwait(false);
            return new CompanionPinPairing(channel, challenge);
        }
        catch (Exception ex)
        {
            await channel.DisposeAsync().ConfigureAwait(false);
            throw ex switch
            {
                AuthenticationException => new AppleTvUnreachableException(
                    $"The Apple TV at {host} refuses to start the pairing. After several wrong PINs it does so for a while; wait a few minutes.", ex),
                _ when IsLost(ex) => new AppleTvUnreachableException(
                    $"The device at {host} accepts connections on port {port} but does not answer the pairing. " +
                    "Check the address and the Companion port, and wake or restart the Apple TV.", ex),
                _ => ex,
            };
        }
    }

    public async Task<IPinPairing> StartAirPlayAsync(string host, int port, CancellationToken cancellationToken)
    {
        HttpConnection? connection = null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(ConnectTimeout);
        try
        {
            connection = await HttpConnection.ConnectAsync(host, port, limit.Token).ConfigureAwait(false);
            var procedure = new AirPlayHapPairSetupProcedure(connection, new SrpAuthHandler());
            await procedure.StartPairingAsync().ConfigureAwait(false);
            return new AirPlayPinPairing(connection, procedure);
        }
        catch (Exception ex) when (IsFailure(ex))
        {
            connection?.Dispose();
            cancellationToken.ThrowIfCancellationRequested();
            if (ex is AuthenticationException or KeyNotFoundException)
                throw new AppleTvUnreachableException(
                    $"The Apple TV at {host} refuses to start the AirPlay pairing. After several wrong PINs it does so for a while; wait a few minutes.", ex);
            throw new AppleTvUnreachableException(
                $"The Apple TV at {host} does not start the AirPlay pairing on port {port}. " +
                "Switch AirPlay on in its settings, or finish without Now playing.", ex);
        }
    }

    private static bool IsLost(Exception ex) => ex is ProtocolException or InvalidOperationException or IOException;

    private static bool IsFailure(Exception ex) =>
        ex is SocketException or IOException or OperationCanceledException or TimeoutException or InvalidOperationException
            or KeyNotFoundException or UnauthorizedAccessException or AuthenticationException;

    private sealed class CompanionPinPairing(CompanionChannel channel, Dictionary<int, byte[]> challenge) : IPinPairing
    {
        public async Task<HapCredentials> FinishAsync(int pin, CancellationToken cancellationToken)
        {
            try
            {
                return await CompanionHandshake.FinishPairingAsync(
                    channel, challenge, pin, CompanionLink.ControllerName, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsLost(ex))
            {
                throw new AppleTvUnreachableException("The Apple TV did not finish the pairing.", ex);
            }
        }

        public ValueTask DisposeAsync() => channel.DisposeAsync();
    }

    private sealed class AirPlayPinPairing(HttpConnection connection, AirPlayHapPairSetupProcedure procedure) : IPinPairing
    {
        public async Task<HapCredentials> FinishAsync(int pin, CancellationToken cancellationToken)
        {
            try
            {
                return await procedure.FinishPairingAsync(pin, CompanionLink.ControllerName).WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsFailure(ex) && !AirPlayRefusal.Is(ex))
            {
                cancellationToken.ThrowIfCancellationRequested();
                throw new AppleTvUnreachableException("The Apple TV did not finish the AirPlay pairing.", ex);
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new AuthenticationException("The Apple TV rejected the AirPlay PIN.", ex);
            }
        }

        public ValueTask DisposeAsync()
        {
            connection.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
