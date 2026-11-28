using Reeve.PluginAbstractions;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

internal sealed class DiscoveryRecorder
{
    private readonly List<TypedDiscoveredDevice> devices = [];
    private readonly List<(int Count, TaskCompletionSource Signal)> waiters = [];

    public IReadOnlyList<TypedDiscoveredDevice> Devices
    {
        get { lock (devices) return devices.ToArray(); }
    }

    public static DiscoveryRecorder AttachTo(IDeviceEventSink sink, Func<TypedDiscoveredDevice, bool>? refuse = null)
    {
        var recorder = new DiscoveryRecorder();
        sink.DeviceDiscoveredAsync(Arg.Any<TypedDiscoveredDevice>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var device = (TypedDiscoveredDevice)call[0];
                if (refuse?.Invoke(device) == true) throw new InvalidOperationException("publish failed");
                recorder.Record(device);
                return Task.CompletedTask;
            });
        return recorder;
    }

    public void Record(TypedDiscoveredDevice device)
    {
        TaskCompletionSource[] reached;
        lock (devices)
        {
            devices.Add(device);
            reached = waiters.Where(w => devices.Count >= w.Count).Select(w => w.Signal).ToArray();
            waiters.RemoveAll(w => devices.Count >= w.Count);
        }
        foreach (var signal in reached) signal.TrySetResult();
    }

    public Task WhenCountAsync(int count)
    {
        lock (devices)
        {
            if (devices.Count >= count) return Task.CompletedTask;
            var signal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add((count, signal));
            return signal.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }
}
