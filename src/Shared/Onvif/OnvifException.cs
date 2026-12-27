namespace Reeve.Plugins.Shared.Onvif;

public class OnvifException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class OnvifUnansweredException(string message, bool mayHaveRun, Exception? inner = null)
    : OnvifException(message, inner)
{
    public bool MayHaveRun { get; } = mayHaveRun;
}

public sealed class OnvifRefusedException(string message) : OnvifException(message);

public sealed class OnvifAccessException(string message) : OnvifException(message);
