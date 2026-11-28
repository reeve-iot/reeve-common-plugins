namespace Reeve.Plugins.MideaAc.Protocol;

internal sealed class MideaProtocolException : Exception
{
    public MideaProtocolException(string message)
        : base(message)
    {
    }

    public MideaProtocolException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
