using System.Text.Json;

namespace Reeve.Plugins.FrigateEvents.Frigate;

public static class FrigateCameraActivity
{
    public static bool IsMoving(string payload, string camera)
    {
        try
        {
            using var document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object
                && document.RootElement.TryGetProperty(camera, out var entry)
                && entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("motion", out var motion)
                && motion.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }
}
