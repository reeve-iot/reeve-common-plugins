using System.Text.Json.Nodes;

namespace Reeve.Plugins.TpLink.Simulator;

public sealed class KasaBrain(DeviceFace face, Faults faults, DeviceLog log)
{
    private readonly Lock gate = new();

    public string Handle(string message)
    {
        lock (gate)
        {
            log.Add(message);
            if (Parse(message) is not { } asked)
            {
                return """{"err_code":-10001,"err_msg":"json format error"}""";
            }

            var children = (asked["context"]?["child_ids"] as JsonArray)?.Select(id => (string)id!).ToList();
            var reply = new JsonObject();
            foreach (var (module, methods) in asked.Where(entry => entry.Key != "context"))
            {
                if (methods is not JsonObject calls)
                {
                    reply[module] = Error(-1, "module not support");
                    continue;
                }

                var answers = new JsonObject();
                foreach (var (method, arguments) in calls)
                {
                    answers[method] = Call(module, method, arguments as JsonObject ?? [], children);
                }

                reply[module] = answers;
            }

            return reply.ToJsonString();
        }
    }

    private static JsonObject? Parse(string message)
    {
        try
        {
            return JsonNode.Parse(message) as JsonObject;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private JsonObject Call(string module, string method, JsonObject arguments, List<string>? children) => (module, method) switch
    {
        ("system", "get_sysinfo") => Describe(),
        ("system", "set_relay_state") when !face.IsLight || face.IsDimmer => Write(() => Relay((int)arguments["state"]! == 1, children)),
        ("smartlife.iot.dimmer", "set_brightness") when face.IsDimmer => Write(() => face.Brightness = (int)arguments["brightness"]!),
        ("smartlife.iot.smartbulb.lightingservice", "transition_light_state") when face is { IsLight: true, IsDimmer: false, Length: 0 } => Light(arguments),
        ("smartlife.iot.lightStrip", "set_light_state") when face.Length > 0 => Light(arguments),
        ("smartlife.iot.dimmer", "set_dimmer_transition") when face.IsDimmer => Write(() =>
        {
            face.Brightness = (int?)arguments["brightness"] is > 0 and var level ? level : face.Brightness;
            face.On = (int?)arguments["brightness"] is not 0;
        }),
        ("emeter" or "smartlife.iot.common.emeter", "get_daystat") when face.Metered => new JsonObject { ["day_list"] = new JsonArray(), ["err_code"] = 0 },
        ("emeter" or "smartlife.iot.common.emeter", "get_monthstat") when face.Metered => new JsonObject { ["month_list"] = new JsonArray(), ["err_code"] = 0 },
        ("emeter", "get_realtime") when face is { IsLight: false, Metered: true } => Meter(children),
        ("smartlife.iot.common.emeter", "get_realtime") when face is { IsLight: true, IsDimmer: false, Metered: true } => Meter(null),
        ("time" or "smartlife.iot.common.timesetting", "get_time") => new JsonObject
        {
            ["year"] = 2024, ["month"] = 5, ["mday"] = 1, ["hour"] = 12, ["min"] = 0, ["sec"] = 0, ["err_code"] = 0,
        },
        ("time" or "smartlife.iot.common.timesetting", "get_timezone") => new JsonObject { ["index"] = 39, ["err_code"] = 0 },
        ("cnCloud" or "smartlife.iot.common.cloud", "get_info") => new JsonObject
        {
            ["username"] = "", ["server"] = "", ["binded"] = 0, ["cld_connection"] = 0, ["illegalType"] = -1, ["stopConnect"] = -1,
            ["tcspStatus"] = -1, ["fwDlPage"] = "", ["tcspInfo"] = "", ["fwNotifyType"] = 0, ["err_code"] = 0,
        },
        ("emeter" or "smartlife.iot.common.emeter", _) => Error(-1, "module not support"),
        _ => Error(-2, "member not support"),
    };

    private JsonObject Light(JsonObject arguments)
    {
        var result = Write(() =>
        {
            face.On = arguments["on_off"] is { } on ? (int)on == 1 : face.On;
            face.Brightness = (int?)arguments["brightness"] ?? face.Brightness;
            face.Hue = (int?)arguments["hue"] ?? face.Hue;
            face.Saturation = (int?)arguments["saturation"] ?? face.Saturation;
            face.Kelvin = (int?)arguments["color_temp"] ?? face.Kelvin;
        });
        return (int)result["err_code"]! == 0 ? Merge(LightState(), result) : result;
    }

    private JsonObject Write(Action apply)
    {
        if (faults.RefusesCommands)
        {
            return Error(-3, "invalid argument");
        }

        if (!faults.IgnoresCommands)
        {
            apply();
        }

        return new JsonObject { ["err_code"] = 0 };
    }

    private void Relay(bool on, List<string>? children)
    {
        if (face.Sockets.Count == 0)
        {
            face.On = on;
            return;
        }

        foreach (var socket in face.Sockets.Where(socket => children is null || children.Contains(face.DeviceId + socket.Id)))
        {
            socket.On = on;
        }
    }

    private JsonObject Meter(List<string>? children)
    {
        var socket = children is null ? null : face.Sockets.FirstOrDefault(candidate => children.Contains(face.DeviceId + candidate.Id));
        var meter = socket?.Meter ?? face.Meter;
        return face.OldMeterUnits
            ? new JsonObject
            {
                ["current"] = meter.Milliamperes / 1000d, ["voltage"] = meter.Millivolts / 1000d,
                ["power"] = meter.Milliwatts / 1000d, ["total"] = meter.WattHours / 1000d, ["err_code"] = 0,
            }
            : new JsonObject
            {
                ["current_ma"] = meter.Milliamperes, ["voltage_mv"] = meter.Millivolts,
                ["power_mw"] = meter.Milliwatts, ["total_wh"] = meter.WattHours, ["err_code"] = 0,
            };
    }

    private JsonObject LightState()
    {
        var shade = new JsonObject { ["mode"] = "normal", ["hue"] = face.Hue, ["saturation"] = face.Saturation, ["color_temp"] = face.Kelvin, ["brightness"] = face.Brightness };
        return face.On
            ? Merge(new JsonObject { ["on_off"] = 1 }, shade)
            : new JsonObject { ["on_off"] = 0, ["dft_on_state"] = shade };
    }

    private JsonObject Describe()
    {
        var info = new JsonObject
        {
            ["sw_ver"] = "1.0.6 Build 180627 Rel.081000",
            ["hw_ver"] = "1.0",
            ["model"] = face.Model,
            ["deviceId"] = face.DeviceId,
            ["oemId"] = "00000000000000000000000000000001",
            ["hwId"] = "00000000000000000000000000000002",
            ["rssi"] = -58,
            ["alias"] = face.Name,
            ["err_code"] = 0,
        };

        return face is { IsLight: true, IsDimmer: false } ? DescribeLamp(info) : DescribePlug(info);
    }

    private JsonObject DescribeLamp(JsonObject info)
    {
        info["mic_type"] = "IOT.SMARTBULB";
        info["mic_mac"] = face.MacText("");
        info["is_dimmable"] = face.Dims ? 1 : 0;
        info["is_color"] = face.Colours ? 1 : 0;
        info["is_variable_color_temp"] = face.Whites ? 1 : 0;
        info["light_state"] = LightState();
        info["preferred_state"] = new JsonArray();
        info["ctrl_protocols"] = new JsonObject { ["name"] = "Linkie", ["version"] = "1.0" };
        if (face.Length > 0)
        {
            info["length"] = face.Length;
            info["lighting_effect_state"] = new JsonObject { ["enable"] = 0, ["name"] = "", ["custom"] = 0, ["id"] = "", ["brightness"] = 0 };
        }

        return info;
    }

    private JsonObject DescribePlug(JsonObject info)
    {
        info["type"] = "IOT.SMARTPLUGSWITCH";
        info["mac"] = face.MacText(":");
        info["dev_name"] = face.DeviceName;
        info["feature"] = face.Metered ? "TIM:ENE" : "TIM";
        info["led_off"] = 0;
        info["updating"] = 0;
        info["active_mode"] = "none";
        if (face.Sockets.Count > 0)
        {
            info["child_num"] = face.Sockets.Count;
            info["children"] = new JsonArray([.. face.Sockets.Select(socket => (JsonNode)new JsonObject
            {
                ["id"] = face.DeviceId + socket.Id, ["state"] = socket.On ? 1 : 0, ["alias"] = socket.Name, ["on_time"] = 0,
                ["next_action"] = new JsonObject { ["type"] = -1 },
            })]);
        }
        else
        {
            info["relay_state"] = face.On ? 1 : 0;
            info["on_time"] = 0;
        }

        if (face.IsDimmer)
        {
            info["brightness"] = face.Brightness;
        }

        return info;
    }

    private static JsonObject Merge(JsonObject into, JsonObject from)
    {
        foreach (var (key, value) in from)
        {
            into[key] = value?.DeepClone();
        }

        return into;
    }

    private static JsonObject Error(int code, string message) => new() { ["err_code"] = code, ["err_msg"] = message };
}
