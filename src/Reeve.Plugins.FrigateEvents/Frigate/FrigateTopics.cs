namespace Reeve.Plugins.FrigateEvents.Frigate;

public sealed class FrigateTopics(string prefix, string cameraName)
{
    public string Prefix { get; } = string.IsNullOrWhiteSpace(prefix) ? "frigate" : prefix.Trim().TrimEnd('/');
    public string CameraName { get; } = cameraName;

    public string Events => $"{Prefix}/events";
    public string Available => $"{Prefix}/available";
    public string CameraActivity => $"{Prefix}/camera_activity";
    public string OnConnect => $"{Prefix}/onConnect";
    public string Motion => $"{Prefix}/{CameraName}/motion";
    public string MotionState => $"{Prefix}/{CameraName}/motion/state";
    public string MotionThresholdState => $"{Prefix}/{CameraName}/motion_threshold/state";
    public string DetectState => $"{Prefix}/{CameraName}/detect/state";
    public string EnabledState => $"{Prefix}/{CameraName}/enabled/state";
    public string MotionSet => $"{Prefix}/{CameraName}/motion/set";
    public string MotionThresholdSet => $"{Prefix}/{CameraName}/motion_threshold/set";

    public string Audio => $"{Prefix}/{CameraName}/audio/+";

    public string AudioSet => $"{Prefix}/{CameraName}/audio/set";

    public IReadOnlyList<string> SubscriptionsFor(bool withAudio, bool withMotion = false)
    {
        var subscriptions = withAudio
            ? new List<string> { Events, Available, Motion, MotionState, MotionThresholdState, DetectState, Audio }
            : new List<string> { Events, Available, Motion, MotionState, MotionThresholdState, DetectState };
        if (withMotion) subscriptions.AddRange([CameraActivity, EnabledState]);
        return subscriptions;
    }

    public string? AudioSuffix(string topic)
    {
        var audioPrefix = $"{Prefix}/{CameraName}/audio/";
        return topic is not null && topic.StartsWith(audioPrefix, StringComparison.Ordinal)
            && topic.IndexOf('/', audioPrefix.Length) < 0
            ? topic[audioPrefix.Length..]
            : null;
    }
}
