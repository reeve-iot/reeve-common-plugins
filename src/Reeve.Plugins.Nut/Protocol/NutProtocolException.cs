namespace Reeve.Plugins.Nut.Protocol;

internal sealed class NutProtocolException(string message) : Exception(message);

internal sealed class NutErrorException(string code) : Exception($"upsd returned ERR {code}")
{
    public string Code { get; } = code;
}
