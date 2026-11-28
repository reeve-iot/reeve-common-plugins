namespace Reeve.Plugins.Notifications;

public sealed class PushDeviceUnregisteredException(string message) : InvalidOperationException(message);
