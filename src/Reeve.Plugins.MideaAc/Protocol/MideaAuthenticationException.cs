namespace Reeve.Plugins.MideaAc.Protocol;

internal sealed class MideaAuthenticationException : Exception
{
    public MideaAuthenticationException(string message)
        : base(message)
    {
    }

    public MideaAuthenticationException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}
