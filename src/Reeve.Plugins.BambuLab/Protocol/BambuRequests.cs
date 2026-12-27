using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.BambuLab.Protocol;

internal sealed record BambuRequest(string Sequence, string Command, string Payload);

internal sealed class BambuRequests
{
    private int sequence = RandomNumberGenerator.GetInt32(1_000_000, 1_000_000_000);

    public BambuRequest GetVersion() => Envelope("info", "get_version");

    public BambuRequest PushAll() => Envelope("pushing", "pushall");

    public BambuRequest Print(string command) => Envelope("print", command);

    public BambuRequest PrintSpeed(int level) =>
        Envelope("print", "print_speed", body => body["param"] = level.ToString(CultureInfo.InvariantCulture));

    public BambuRequest Gcode(string line) => Envelope("print", "gcode_line", body => body["param"] = line + "\n");

    public BambuRequest Led(string node, bool on) => Envelope("system", "ledctrl", body =>
    {
        body["led_node"] = node;
        body["led_mode"] = on ? "on" : "off";
        body["led_on_time"] = 500;
        body["led_off_time"] = 500;
        body["loop_times"] = 0;
        body["interval_time"] = 0;
    });

    private BambuRequest Envelope(string section, string command, Action<JsonObject>? fill = null)
    {
        var id = Interlocked.Increment(ref sequence).ToString(CultureInfo.InvariantCulture);
        var body = new JsonObject
        {
            ["sequence_id"] = id,
            ["command"] = command,
        };
        fill?.Invoke(body);
        return new BambuRequest(id, command, new JsonObject { [section] = body }.ToJsonString());
    }
}
