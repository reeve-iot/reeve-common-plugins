using System.Globalization;
using System.Text;

namespace Reeve.Plugins.HomeKitController.Protocol;

internal sealed record HapMessage(bool IsEvent, int StatusCode, byte[] Body);

internal static class HapHttp
{
    public const string PairingContentType = "application/pairing+tlv8";
    public const string JsonContentType = "application/hap+json";

    public const int MaxMessageBytes = 2 * MaxBodyBytes;

    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxBodyBytes = 8 * 1024 * 1024;

    private static readonly byte[] HeaderEnd = "\r\n\r\n"u8.ToArray();
    private static readonly byte[] LineEnd = "\r\n"u8.ToArray();

    public static byte[] BuildRequest(string method, string target, string host, string? contentType, ReadOnlySpan<byte> body)
    {
        var head = new StringBuilder()
            .Append(method).Append(' ').Append(target).Append(" HTTP/1.1\r\n")
            .Append("Host: ").Append(host).Append("\r\n");
        if (contentType is not null)
        {
            head.Append("Content-Type: ").Append(contentType).Append("\r\n")
                .Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
        }

        head.Append("\r\n");
        var headBytes = Encoding.ASCII.GetBytes(head.ToString());
        var request = new byte[headBytes.Length + body.Length];
        headBytes.CopyTo(request, 0);
        body.CopyTo(request.AsSpan(headBytes.Length));
        return request;
    }

    public static bool TryParse(ReadOnlySpan<byte> buffer, out HapMessage? message, out int consumed)
    {
        message = null;
        consumed = 0;

        var headerLength = buffer.IndexOf(HeaderEnd);
        if (headerLength < 0)
        {
            if (buffer.Length > MaxHeaderBytes)
            {
                throw new HapProtocolException("The accessory sent a response header larger than 16 KiB.");
            }

            return false;
        }

        var lines = Encoding.ASCII.GetString(buffer[..headerLength]).Split("\r\n");
        var (isEvent, status) = ParseStatusLine(lines[0]);
        var (contentLength, chunked) = ParseHeaders(lines);

        var bodyStart = headerLength + HeaderEnd.Length;
        if (chunked)
        {
            if (!TryReadChunked(buffer[bodyStart..], out var body, out var bodyConsumed))
            {
                return false;
            }

            message = new HapMessage(isEvent, status, body);
            consumed = bodyStart + bodyConsumed;
            return true;
        }

        var length = contentLength ?? 0;
        if (buffer.Length - bodyStart < length)
        {
            return false;
        }

        message = new HapMessage(isEvent, status, buffer.Slice(bodyStart, length).ToArray());
        consumed = bodyStart + length;
        return true;
    }

    private static (int? ContentLength, bool Chunked) ParseHeaders(string[] lines)
    {
        int? contentLength = null;
        var chunked = false;
        foreach (var line in lines.Skip(1))
        {
            var separator = line.IndexOf(':', StringComparison.Ordinal);
            if (separator <= 0)
            {
                continue;
            }

            var name = line[..separator].Trim();
            var value = line[(separator + 1)..].Trim();
            if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
            {
                contentLength = ParseContentLength(value);
            }
            else if (name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase))
            {
                chunked = value.Contains("chunked", StringComparison.OrdinalIgnoreCase);
            }
        }

        return (contentLength, chunked);
    }

    private static int ParseContentLength(string value)
    {
        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) || parsed > MaxBodyBytes)
        {
            throw new HapProtocolException("The accessory sent a response with an unusable Content-Length.");
        }

        return parsed;
    }

    private static int ParseChunkSize(string sizeText, long assembled)
    {
        var extension = sizeText.IndexOf(';', StringComparison.Ordinal);
        if (extension >= 0)
        {
            sizeText = sizeText[..extension];
        }

        if (!int.TryParse(sizeText.Trim(), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var size)
            || size < 0
            || assembled + size > MaxBodyBytes)
        {
            throw new HapProtocolException("The accessory sent a chunked response with an unusable chunk size.");
        }

        return size;
    }

    private static (bool IsEvent, int Status) ParseStatusLine(string line)
    {
        var parts = line.Split(' ', 3);
        var isEvent = parts[0].StartsWith("EVENT/", StringComparison.Ordinal);
        if ((!isEvent && !parts[0].StartsWith("HTTP/", StringComparison.Ordinal))
            || parts.Length < 2
            || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var status))
        {
            throw new HapProtocolException("The accessory sent something that is not an HTTP response.");
        }

        return (isEvent, status);
    }

    private static bool TryReadChunked(ReadOnlySpan<byte> buffer, out byte[] body, out int consumed)
    {
        body = [];
        consumed = 0;
        using var assembled = new MemoryStream();
        var position = 0;

        while (true)
        {
            var lineLength = buffer[position..].IndexOf(LineEnd);
            if (lineLength < 0)
            {
                return false;
            }

            var size = ParseChunkSize(Encoding.ASCII.GetString(buffer.Slice(position, lineLength)), assembled.Length);
            position += lineLength + LineEnd.Length;
            if (size == 0)
            {
                var trailerEnd = buffer[(position - LineEnd.Length)..].IndexOf(HeaderEnd);
                if (trailerEnd < 0)
                {
                    return false;
                }

                consumed = position - LineEnd.Length + trailerEnd + HeaderEnd.Length;
                body = assembled.ToArray();
                return true;
            }

            if (buffer.Length - position < size + LineEnd.Length)
            {
                return false;
            }

            assembled.Write(buffer.Slice(position, size));
            position += size + LineEnd.Length;
        }
    }
}
