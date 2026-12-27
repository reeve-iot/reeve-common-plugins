using System.Text;
using System.Text.Json.Nodes;

namespace Reeve.Plugins.TpLink.Simulator;

public sealed class SmartBrain(DeviceFace face, Faults faults, DeviceLog log)
{
    private const int PageSize = 4;
    private readonly Lock gate = new();

    public string Handle(string message)
    {
        lock (gate)
        {
            log.Add(message);
            return Answer((JsonObject)JsonNode.Parse(message)!, null).ToJsonString();
        }
    }

    private JsonObject Answer(JsonObject asked, Socket? socket)
    {
        var arguments = asked["params"] as JsonObject ?? [];
        return (string?)asked["method"] switch
        {
            "multipleRequest" => Fine(new JsonObject
            {
                ["responses"] = new JsonArray([.. ((JsonArray)arguments["requests"]!).Select(part =>
                {
                    var answer = Answer((JsonObject)part!, socket);
                    answer["method"] = (string?)part!["method"];
                    return (JsonNode)answer;
                })]),
            }),
            "component_nego" => Fine(new JsonObject { ["component_list"] = Components(socket) }),
            "get_device_info" => Fine(socket is null ? Describe() : Describe(socket)),
            "set_device_info" => Write(arguments, socket),
            "get_child_device_list" when socket is null && face.Sockets.Count > 0 => Children(arguments, child => Describe(child)),
            "get_child_device_component_list" when socket is null && face.Sockets.Count > 0 => Children(arguments, child => new JsonObject
            {
                ["device_id"] = ChildId(child), ["component_list"] = Components(child),
            }, "child_component_list"),
            "control_child" when socket is null && face.Sockets.FirstOrDefault(child => ChildId(child) == (string?)arguments["device_id"]) is { } child =>
                Fine(new JsonObject { ["responseData"] = Answer((JsonObject)arguments["requestData"]!, child) }),
            "get_energy_usage" when Meters(socket) is { } meter => Fine(new JsonObject
            {
                ["today_runtime"] = 60, ["month_runtime"] = 600, ["today_energy"] = meter.WattHours, ["month_energy"] = meter.WattHours * 10,
                ["local_time"] = "2024-05-01 12:00:00", ["current_power"] = meter.Milliwatts,
            }),
            "get_emeter_data" when Meters(socket) is { } meter && !face.OldMeterUnits => Fine(new JsonObject
            {
                ["current_ma"] = meter.Milliamperes, ["voltage_mv"] = meter.Millivolts, ["power_mw"] = meter.Milliwatts, ["energy_wh"] = meter.WattHours * 20,
            }),
            "get_emeter_vgain_igain" when Meters(socket) is not null && !face.OldMeterUnits => Fine(new JsonObject { ["igain"] = 11_101, ["vgain"] = 125_864 }),
            "get_current_power" when Meters(socket) is { } meter => Fine(new JsonObject { ["current_power"] = meter.Milliwatts / 1000 }),
            "get_device_time" => Fine(new JsonObject { ["region"] = "Europe/Berlin", ["time_diff"] = 60, ["timestamp"] = 1_714_561_200 }),
            _ => new JsonObject { ["error_code"] = -1001 },
        };
    }

    private Meter? Meters(Socket? socket) => !face.Metered ? null : socket?.Meter ?? (face.Sockets.Count == 0 ? face.Meter : null);

    private JsonObject Children(JsonObject arguments, Func<Socket, JsonObject> describe, string name = "child_device_list")
    {
        var start = (int?)arguments["start_index"] ?? 0;
        return Fine(new JsonObject
        {
            [name] = new JsonArray([.. face.Sockets.Skip(start).Take(PageSize).Select(child => (JsonNode)describe(child))]),
            ["start_index"] = start,
            ["sum"] = face.Sockets.Count,
        });
    }

    private JsonObject Write(JsonObject arguments, Socket? socket)
    {
        if (faults.RefusesCommands || Outside(arguments))
        {
            return new JsonObject { ["error_code"] = -1008 };
        }

        if (!faults.IgnoresCommands)
        {
            var on = (bool?)arguments["device_on"];
            if (socket is not null)
            {
                socket.On = on ?? socket.On;
            }
            else
            {
                face.On = on ?? face.On;
                face.Brightness = (int?)arguments["brightness"] ?? face.Brightness;
                face.Hue = (int?)arguments["hue"] ?? face.Hue;
                face.Saturation = (int?)arguments["saturation"] ?? face.Saturation;
                face.Kelvin = (int?)arguments["color_temp"] ?? face.Kelvin;
            }
        }

        return new JsonObject { ["error_code"] = 0 };
    }

    private static bool Outside(JsonObject arguments) =>
        (int?)arguments["brightness"] is < 1 or > 100
        || (int?)arguments["hue"] is < 0 or > 360
        || (int?)arguments["saturation"] is < 0 or > 100
        || (int?)arguments["color_temp"] is (< 2500 and not 0) or > 6500;

    private JsonObject Describe()
    {
        var info = new JsonObject
        {
            ["device_id"] = face.DeviceId,
            ["fw_ver"] = "1.2.3 Build 230425 Rel.142542",
            ["hw_ver"] = "1.0",
            ["type"] = face.SmartType,
            ["model"] = face.Model,
            ["mac"] = face.MacText("-"),
            ["nickname"] = Base64(face.Name),
            ["avatar"] = "plug",
            ["ip"] = "192.0.2.10",
            ["oem_id"] = "00000000000000000000000000000001",
            ["hw_id"] = "00000000000000000000000000000002",
            ["fw_id"] = "00000000000000000000000000000000",
            ["specs"] = "",
            ["lang"] = "en_US",
            ["has_set_location_info"] = false,
            ["ssid"] = Base64("home"),
            ["rssi"] = -47,
            ["signal_level"] = 3,
            ["region"] = "Europe/Berlin",
            ["time_diff"] = 60,
            ["overheated"] = false,
        };
        if (face.Sockets.Count > 0)
        {
            return info;
        }

        info["device_on"] = face.On;
        info["on_time"] = 0;
        if (face.Dims)
        {
            info["brightness"] = face.Brightness;
        }

        if (face.Colours)
        {
            info["hue"] = face.Hue;
            info["saturation"] = face.Saturation;
        }

        if (face.Whites || face.Colours)
        {
            info["color_temp"] = face.Kelvin;
            info["color_temp_range"] = new JsonArray(2500, 6500);
        }

        return info;
    }

    private JsonObject Describe(Socket socket) => new()
    {
        ["device_id"] = ChildId(socket),
        ["original_device_id"] = face.DeviceId,
        ["parent_device_id"] = face.DeviceId,
        ["type"] = face.SmartType,
        ["category"] = "plug.powerstrip.sub-plug",
        ["model"] = face.Model,
        ["mac"] = face.MacText(""),
        ["fw_ver"] = "1.2.3 Build 230425 Rel.142542",
        ["hw_ver"] = "1.0",
        ["nickname"] = Base64(socket.Name),
        ["avatar"] = "plug",
        ["oem_id"] = "00000000000000000000000000000001",
        ["hw_id"] = "00000000000000000000000000000002",
        ["fw_id"] = "00000000000000000000000000000000",
        ["bind_count"] = 1,
        ["region"] = "Europe/Berlin",
        ["position"] = Position(socket),
        ["slot_number"] = face.Sockets.Count,
        ["device_on"] = socket.On,
        ["on_time"] = 0,
        ["overheat_status"] = "normal",
        ["status"] = "online",
    };

    private JsonArray Components(Socket? socket)
    {
        List<string> names = ["device", "time"];
        if (face.Sockets.Count > 0 && socket is null)
        {
            names.AddRange(["child_device", "control_child"]);
        }

        if (Meters(socket) is not null)
        {
            names.Add("energy_monitoring");
        }

        if (face.Dims)
        {
            names.Add("brightness");
        }

        if (face.Colours)
        {
            names.Add("color");
        }

        if (face.Colours || face.Whites)
        {
            names.Add("color_temperature");
        }

        var version = face.OldMeterUnits ? 1 : 2;
        return new JsonArray([.. names.Select(name => (JsonNode)new JsonObject { ["id"] = name, ["ver_code"] = name == "energy_monitoring" ? version : 1 })]);
    }

    private int Position(Socket socket) => face.Sockets.IndexOf(socket) + 1;

    private string ChildId(Socket socket) => face.DeviceId + socket.Id;

    private static string Base64(string text) => Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static JsonObject Fine(JsonObject result) => new() { ["result"] = result, ["error_code"] = 0 };
}
