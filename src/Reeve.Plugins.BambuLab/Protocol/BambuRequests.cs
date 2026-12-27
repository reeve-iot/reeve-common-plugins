using System.Globalization;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.BambuLab.Protocol;

internal sealed class BambuRequests
{
    private int sequence;

    public string GetVersion() => Envelope("info", "get_version");

    public string PushAll() => Envelope("pushing", "pushall");

    public string Print(string command) => Envelope("print", command);

    public string PrintSpeed(int level) =>
        Envelope("print", "print_speed", body => body["param"] = level.ToString(CultureInfo.InvariantCulture));

    public string Gcode(string line) => Envelope("print", "gcode_line", body => body["param"] = line + "\n");

    public string Led(string node, bool on) => Envelope("system", "ledctrl", body =>
    {
        body["led_node"] = node;
        body["led_mode"] = on ? "on" : "off";
        body["led_on_time"] = 500;
        body["led_off_time"] = 500;
        body["loop_times"] = 0;
        body["interval_time"] = 0;
    });

    private string Envelope(string section, string command, Action<JsonObject>? fill = null)
    {
        var body = new JsonObject
        {
            ["sequence_id"] = Interlocked.Increment(ref sequence).ToString(CultureInfo.InvariantCulture),
            ["command"] = command,
        };
        fill?.Invoke(body);
        return new JsonObject { [section] = body }.ToJsonString();
    }
}
