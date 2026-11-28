namespace Reeve.Plugins.MideaAc.Cloud;

internal sealed record MideaCloudToken
{
    public required string Token { get; init; }

    public required string Key { get; init; }

    public required bool FromLittleEndianUdpid { get; init; }

    public override string ToString() =>
        $"MideaCloudToken {{ Token = (set, redacted, {Token.Length} chars), " +
        $"Key = (set, redacted, {Key.Length} chars), LittleEndianUdpid = {FromLittleEndianUdpid} }}";
}
