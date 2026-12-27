using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.TpLink.Protocol;

internal sealed class KasaTcpLink(IPEndPoint endPoint, TimeSpan timeout, TimeProvider clock) : IDeviceLink
{
    private const int HeaderLength = 4;
    private const int MaxReplyLength = 256 * 1024;

    public async Task<JsonObject> AskAsync(JsonObject message, bool maySignIn, CancellationToken cancellationToken)
    {
        using var patience = new CancellationTokenSource(timeout, clock);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, patience.Token);
        try
        {
            using var socket = new Socket(endPoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            await socket.ConnectAsync(endPoint, linked.Token).ConfigureAwait(false);
            await using var stream = new NetworkStream(socket);

            var body = AutokeyCipher.Encrypt(TpLinkJson.Bytes(message));
            var packet = new byte[HeaderLength + body.Length];
            BinaryPrimitives.WriteInt32BigEndian(packet, body.Length);
            body.CopyTo(packet, HeaderLength);
            await stream.WriteAsync(packet, linked.Token).ConfigureAwait(false);

            var header = new byte[HeaderLength];
            await stream.ReadExactlyAsync(header, linked.Token).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadInt32BigEndian(header);
            if (length is <= 0 or > MaxReplyLength)
            {
                throw new TpLinkDamagedReplyException("The device announced an answer of an impossible length.");
            }

            var reply = new byte[length];
            await stream.ReadExactlyAsync(reply, linked.Token).ConfigureAwait(false);
            return TpLinkJson.Parse(AutokeyCipher.Decrypt(reply));
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TpLinkUnreachableException($"The device at {endPoint.Address} did not answer in time.", ex);
        }
        catch (Exception ex) when (ex is SocketException or IOException)
        {
            throw new TpLinkUnreachableException($"The device at {endPoint.Address} could not be reached: {ex.Message}", ex);
        }
    }
}
