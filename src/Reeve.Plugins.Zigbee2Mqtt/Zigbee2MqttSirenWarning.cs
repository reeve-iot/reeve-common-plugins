namespace Reeve.Plugins.Zigbee2Mqtt;

internal static class Zigbee2MqttSirenWarning
{
    internal const string WarningModeStop = "stop";

    private static readonly string[] WarningLevelValues = ["low", "medium", "high", "very_high"];

    private static readonly int[] WarningLevelPercents = [25, 50, 75, 100];

    internal static int? WarningLevelToPercent(string? level)
    {
        if (level == null) return null;
        for (var i = 0; i < WarningLevelValues.Length; i++)
        {
            if (string.Equals(level, WarningLevelValues[i], StringComparison.OrdinalIgnoreCase))
            {
                return WarningLevelPercents[i];
            }
        }
        return null;
    }

    internal static string PercentToWarningLevel(double percent)
    {
        var clamped = Math.Clamp(percent, 0, 100);
        var bestIndex = 0;
        var bestDistance = double.MaxValue;
        for (var i = 0; i < WarningLevelPercents.Length; i++)
        {
            var distance = Math.Abs(clamped - WarningLevelPercents[i]);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                bestIndex = i;
            }
        }
        return WarningLevelValues[bestIndex];
    }
}
