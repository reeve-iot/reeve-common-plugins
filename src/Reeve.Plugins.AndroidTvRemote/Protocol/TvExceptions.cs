namespace Reeve.Plugins.AndroidTvRemote.Protocol;

internal sealed class TvUnreachableException(string message, Exception? inner = null) : Exception(message, inner);

internal sealed class TvForgotReeveException(string message, Exception? inner = null) : Exception(message, inner);

internal sealed class OtherTvException(string message) : Exception(message);

internal sealed class TvLinkLostException(string message, Exception? inner = null) : Exception(message, inner);
