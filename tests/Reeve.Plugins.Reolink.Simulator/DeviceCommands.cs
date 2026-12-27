using System.Text.Json.Nodes;

namespace Reeve.Plugins.Reolink.Simulator;

internal static class DeviceCommands
{
    public static JsonObject? Answer(SimulatedDevice device, string name, int action, JsonObject param)
    {
        switch (name)
        {
            case "GetDevInfo": return Value(name, new JsonObject { ["DevInfo"] = DevInfo(device) });
            case "GetChannelstatus": return Value(name, ChannelStatus(device));
            case "GetAbility": return Value(name, new JsonObject { ["Ability"] = Ability(device) });
            case "GetNetPort": return Value(name, new JsonObject { ["NetPort"] = NetPort(device) });
            case "GetLocalLink": return Value(name, new JsonObject { ["LocalLink"] = LocalLink(device) });
            case "GetP2p": return Value(name, new JsonObject { ["P2p"] = new JsonObject { ["enable"] = 0, ["uid"] = device.Uid } });
            case "GetHddInfo": return Value(name, new JsonObject { ["HddInfo"] = new JsonArray() });
            case "GetUser": return Value(name, new JsonObject { ["User"] = new JsonArray(new JsonObject { ["level"] = "admin", ["userName"] = device.Username }) });
            case "GetTime": return Value(name, Time());
            case "AudioAlarmPlay": return AudioAlarmPlay(device, name, param);
        }

        var index = ChannelIndex(param);
        var channel = device.Channels.FirstOrDefault(c => c.Index == index);
        if (channel is null)
        {
            return ReolinkSimulator.Failure(name, -4, "parameters error");
        }

        if (!channel.Online)
        {
            return ReolinkSimulator.Failure(name, -17, "channel offline");
        }

        return name switch
        {
            "GetChnTypeInfo" => Value(name, new JsonObject { ["channel"] = index, ["firmVer"] = device.FirmwareVersion, ["typeInfo"] = channel.Model }),
            "GetOsd" => Value(name, new JsonObject { ["Osd"] = Osd(channel) }),
            "GetEnc" => Value(name, new JsonObject { ["Enc"] = Enc(channel) }),
            "GetRtspUrl" => Value(name, new JsonObject { ["rtspUrl"] = RtspUrl(device, channel) }),
            "GetMdState" => Value(name, new JsonObject { ["state"] = Flag(channel.Motion) }),
            "GetAiState" => channel.AiClasses.Count == 0 ? null : Value(name, AiState(channel)),
            "GetEvents" => channel.AnswersGetEvents ? Value(name, Events(channel)) : null,
            "GetIsp" => Value(name, new JsonObject { ["Isp"] = Isp(channel) }),
            "SetIsp" => SetIsp(channel, name, param),
            "GetIrLights" => channel.HasInfraredLights
                ? Value(name, new JsonObject { ["IrLights"] = new JsonObject { ["state"] = channel.InfraredState } })
                : null,
            "SetIrLights" => SetIrLights(channel, name, param),
            "GetWhiteLed" => channel.HasFloodlight ? Value(name, new JsonObject { ["WhiteLed"] = WhiteLed(channel) }) : null,
            "SetWhiteLed" => SetWhiteLed(channel, name, param),
            "GetPowerLed" => channel.HasStatusLed
                ? Value(name, new JsonObject { ["PowerLed"] = new JsonObject { ["channel"] = index, ["state"] = channel.StatusLed } })
                : null,
            "SetPowerLed" => SetPowerLed(channel, name, param),
            "GetZoomFocus" => channel.ZoomRange is null ? null : ZoomFocus(channel, name, action),
            "StartZoomFocus" => StartZoomFocus(channel, name, param),
            "GetPtzPreset" => channel.PtzType is 2 or 3 or 5 ? Value(name, new JsonObject { ["PtzPreset"] = Presets(channel) }) : null,
            "PtzCtrl" => PtzCtrl(channel, name, param),
            "GetAudioAlarmV20" => channel.HasSiren ? Value(name, new JsonObject { ["Audio"] = AudioAlarm(channel) }) : null,
            _ => null,
        };
    }

    private static int ChannelIndex(JsonObject param)
    {
        if (param["channel"] is JsonValue direct)
        {
            return direct.GetValue<int>();
        }

        foreach (var (_, member) in param)
        {
            if (member is JsonObject nested && nested["channel"] is JsonValue inner)
            {
                return inner.GetValue<int>();
            }
        }

        return 0;
    }

    private static JsonObject Value(string name, JsonObject value) => new() { ["cmd"] = name, ["code"] = 0, ["value"] = value };

    private static int Flag(bool on) => on ? 1 : 0;

    private static JsonObject DevInfo(SimulatedDevice device) => new()
    {
        ["B485"] = 0,
        ["IOInputNum"] = 0,
        ["IOOutputNum"] = 0,
        ["audioNum"] = device.Channels.Count,
        ["buildDay"] = "build 23061923",
        ["cfgVer"] = "v3.1.0.0",
        ["channelNum"] = device.Channels.Count,
        ["detail"] = "SIMULATED",
        ["diskNum"] = 1,
        ["exactType"] = device.Type,
        ["firmVer"] = device.FirmwareVersion,
        ["frameworkVer"] = 1,
        ["hardVer"] = device.HardwareVersion,
        ["model"] = device.Model,
        ["name"] = device.Name,
        ["pakSuffix"] = "pak,paks",
        ["serial"] = device.Serial,
        ["type"] = device.Type,
        ["wifi"] = 0,
    };

    private static JsonObject ChannelStatus(SimulatedDevice device)
    {
        var status = new JsonArray();
        foreach (var channel in device.Channels)
        {
            status.Add(new JsonObject
            {
                ["channel"] = channel.Index,
                ["name"] = channel.Name,
                ["online"] = Flag(channel.Online),
                ["typeInfo"] = channel.Online ? channel.Model : "",
            });
        }

        return new JsonObject { ["count"] = device.Channels.Count, ["status"] = status };
    }

    private static JsonObject Entry(int version) => new() { ["permit"] = version == 0 ? 0 : 6, ["ver"] = version };

    private static JsonObject Ability(SimulatedDevice device)
    {
        var channels = new JsonArray();
        foreach (var channel in device.Channels)
        {
            channels.Add(new JsonObject
            {
                ["aiTrack"] = Entry(0),
                ["alarmAudio"] = Entry(channel.HasSiren ? 1 : 0),
                ["alarmMd"] = Entry(1),
                ["enc"] = Entry(1),
                ["battery"] = Entry(channel.HasBattery ? 1 : 0),
                [channel.FloodlightAbility] = Entry(channel.HasFloodlight ? 1 : 0),
                ["image"] = Entry(1),
                ["isp"] = Entry(1),
                ["ispDayNight"] = Entry(channel.HasDayNight ? 1 : 0),
                ["ledControl"] = Entry(channel.HasInfraredLights ? 1 : 0),
                ["live"] = Entry(1),
                ["mainEncType"] = Entry(1),
                ["mdAlarm"] = Entry(1),
                ["osd"] = Entry(1),
                [channel.StatusLedAbility] = Entry(channel.HasStatusLed ? 1 : 0),
                ["ptzCtrl"] = Entry(channel.PtzType == 0 ? 0 : 1),
                ["ptzPreset"] = Entry(channel.PtzType is 2 or 3 or 5 ? 1 : 0),
                ["ptzType"] = Entry(channel.PtzType),
                ["snap"] = Entry(1),
                ["supportAi"] = Entry(channel.AiClasses.Count > 0 ? 1 : 0),
                ["supportAiAnimal"] = Entry(channel.AiClasses.Contains("dog_cat") ? 1 : 0),
                ["supportAiPeople"] = Entry(channel.AiClasses.Contains("people") ? 1 : 0),
                ["supportAiVehicle"] = Entry(channel.AiClasses.Contains("vehicle") ? 1 : 0),
                ["supportAudioAlarm"] = Entry(channel.HasSiren ? 1 : 0),
                ["supportDoorbellLight"] = Entry(0),
                ["videoClip"] = Entry(0),
            });
        }

        return new JsonObject
        {
            ["abilityChn"] = channels,
            ["devInfo"] = Entry(1),
            ["onvif"] = Entry(1),
            ["p2p"] = Entry(1),
            ["rtmp"] = Entry(1),
            ["rtsp"] = Entry(3),
            ["scheduleVersion"] = Entry(1),
        };
    }

    private static JsonObject NetPort(SimulatedDevice device) => new()
    {
        ["httpEnable"] = 1,
        ["httpPort"] = 80,
        ["httpsEnable"] = 1,
        ["httpsPort"] = 443,
        ["mediaPort"] = 9000,
        ["onvifEnable"] = 0,
        ["onvifPort"] = 8000,
        ["rtmpEnable"] = 0,
        ["rtmpPort"] = 1935,
        ["rtspEnable"] = Flag(device.RtspEnabled),
        ["rtspPort"] = device.RtspPort,
    };

    private static JsonObject LocalLink(SimulatedDevice device) => new()
    {
        ["activeLink"] = "LAN",
        ["dns"] = new JsonObject { ["auto"] = 1, ["dns1"] = "192.0.2.1", ["dns2"] = "192.0.2.1" },
        ["mac"] = device.Mac,
        ["static"] = new JsonObject { ["gateway"] = "192.0.2.1", ["ip"] = "192.0.2.10", ["mask"] = "255.255.255.0" },
        ["type"] = "DHCP",
    };

    private static JsonObject Time() => new()
    {
        ["Dst"] = new JsonObject { ["enable"] = 0, ["offset"] = 1 },
        ["Time"] = new JsonObject
        {
            ["day"] = 1, ["hour"] = 12, ["hourFmt"] = 0, ["min"] = 0, ["mon"] = 6, ["sec"] = 0,
            ["timeFmt"] = "DD/MM/YYYY", ["timeZone"] = 0, ["year"] = 2026,
        },
    };

    private static JsonObject Osd(SimulatedChannel channel) => new()
    {
        ["bgcolor"] = 0,
        ["channel"] = channel.Index,
        ["osdChannel"] = new JsonObject { ["enable"] = 1, ["name"] = channel.Name, ["pos"] = "Lower Right" },
        ["osdTime"] = new JsonObject { ["enable"] = 1, ["pos"] = "Top Center" },
        ["watermark"] = 1,
    };

    private static JsonObject Enc(SimulatedChannel channel) => new()
    {
        ["audio"] = 1,
        ["channel"] = channel.Index,
        ["mainStream"] = new JsonObject
        {
            ["bitRate"] = 6144, ["frameRate"] = 25, ["gop"] = 2, ["height"] = 2160, ["profile"] = "High",
            ["size"] = "3840*2160", ["vType"] = "h265", ["width"] = 3840,
        },
        ["subStream"] = new JsonObject
        {
            ["bitRate"] = 256, ["frameRate"] = 10, ["gop"] = 4, ["height"] = 360, ["profile"] = "High",
            ["size"] = "640*360", ["vType"] = "h264", ["width"] = 640,
        },
    };

    private static JsonObject RtspUrl(SimulatedDevice device, SimulatedChannel channel)
    {
        var number = (channel.Index + 1).ToString("00");
        return new JsonObject
        {
            ["channel"] = channel.Index,
            ["mainStream"] = $"rtsp://192.0.2.10:{device.RtspPort}/Preview_{number}_main",
            ["subStream"] = $"rtsp://192.0.2.10:{device.RtspPort}/Preview_{number}_sub",
        };
    }

    private static JsonObject Detection(bool supported, bool active) =>
        new() { ["alarm_state"] = Flag(supported && active), ["support"] = Flag(supported) };

    private static JsonObject AiClasses(SimulatedChannel channel)
    {
        var ai = new JsonObject();
        foreach (var known in new[] { "dog_cat", "face", "people", "vehicle", "package" })
        {
            if (known == "package" && !channel.AiClasses.Contains(known))
            {
                continue;
            }

            ai[known] = Detection(channel.AiClasses.Contains(known), channel.ActiveAi.Contains(known));
        }

        if (channel.HasBattery)
        {
            ai["other"] = Detection(supported: true, channel.Motion);
        }

        return ai;
    }

    private static JsonObject AiState(SimulatedChannel channel)
    {
        var state = channel.ReportsAiAsNumbers
            ? new JsonObject(channel.AiClasses.Select(known =>
                KeyValuePair.Create<string, JsonNode?>(known, Flag(channel.ActiveAi.Contains(known)))))
            : AiClasses(channel);
        state["channel"] = channel.Index;
        return state;
    }

    private static JsonObject Events(SimulatedChannel channel) => new()
    {
        ["ai"] = AiClasses(channel),
        ["channel"] = channel.Index,
        ["md"] = Detection(!channel.HasBattery, channel.Motion),
        ["visitor"] = Detection(channel.IsDoorbell, channel.VisitorPressed),
    };

    private static JsonObject Isp(SimulatedChannel channel)
    {
        var isp = new JsonObject
        {
            ["antiFlicker"] = channel.AntiFlicker,
            ["backLight"] = "DynamicRangeControl",
            ["bd_day"] = new JsonObject { ["bright"] = 128, ["dark"] = 128, ["mode"] = "Auto" },
            ["blc"] = 128,
            ["blueGain"] = 128,
            ["cdsType"] = 0,
            ["channel"] = channel.Index,
            ["drc"] = 128,
            ["exposure"] = "Auto",
            ["gain"] = new JsonObject { ["max"] = 62, ["min"] = 1 },
            ["mirroring"] = 0,
            ["nr3d"] = 1,
            ["redGain"] = 128,
            ["rotation"] = 0,
            ["shutter"] = new JsonObject { ["max"] = 125, ["min"] = 0 },
            ["whiteBalance"] = "Auto",
        };
        if (channel.HasDayNight)
        {
            isp["dayNight"] = channel.DayNight;
        }

        return isp;
    }

    private static JsonObject SetIsp(SimulatedChannel channel, string name, JsonObject param)
    {
        if (param["Isp"] is not JsonObject isp || isp["antiFlicker"] is null || isp["whiteBalance"] is null)
        {
            return ReolinkSimulator.Failure(name, -4, "parameters error");
        }

        channel.AntiFlicker = isp["antiFlicker"]!.GetValue<string>();
        if (isp["dayNight"] is { } dayNight)
        {
            var value = dayNight.GetValue<string>();
            if (!channel.HasDayNight || value is not ("Auto" or "Color" or "Black&White"))
            {
                return ReolinkSimulator.Failure(name, -4, "parameters error");
            }

            channel.DayNight = value;
        }

        return ReolinkSimulator.Done(name);
    }

    private static JsonObject? SetIrLights(SimulatedChannel channel, string name, JsonObject param)
    {
        if (!channel.HasInfraredLights)
        {
            return null;
        }

        var state = (param["IrLights"] as JsonObject)?["state"]?.GetValue<string>();
        if (state is not ("Auto" or "Off"))
        {
            return ReolinkSimulator.Failure(name, -4, "parameters error");
        }

        channel.InfraredState = state;
        return ReolinkSimulator.Done(name);
    }

    private static JsonObject WhiteLed(SimulatedChannel channel) => new()
    {
        ["LightingSchedule"] = new JsonObject { ["EndHour"] = 6, ["EndMin"] = 0, ["StartHour"] = 18, ["StartMin"] = 0 },
        ["bright"] = channel.FloodlightBrightness,
        ["channel"] = channel.Index,
        ["mode"] = 1,
        ["state"] = channel.FloodlightState,
        ["wlAiDetectType"] = new JsonObject { ["dog_cat"] = 1, ["face"] = 0, ["people"] = 1, ["vehicle"] = 0 },
    };

    private static JsonObject? SetWhiteLed(SimulatedChannel channel, string name, JsonObject param)
    {
        if (!channel.HasFloodlight)
        {
            return null;
        }

        if (param["WhiteLed"] is not JsonObject led)
        {
            return ReolinkSimulator.Failure(name, -4, "parameters error");
        }

        var state = led["state"]?.GetValue<int>();
        var bright = led["bright"]?.GetValue<int>();
        if (state is not (null or 0 or 1) || bright is < 0 or > 100)
        {
            return ReolinkSimulator.Failure(name, -4, "parameters error");
        }

        channel.FloodlightState = state ?? channel.FloodlightState;
        channel.FloodlightBrightness = bright ?? channel.FloodlightBrightness;
        return ReolinkSimulator.Done(name);
    }

    private static JsonObject? SetPowerLed(SimulatedChannel channel, string name, JsonObject param)
    {
        if (!channel.HasStatusLed)
        {
            return null;
        }

        var state = (param["PowerLed"] as JsonObject)?["state"]?.GetValue<string>();
        if (state is not ("On" or "Off"))
        {
            return ReolinkSimulator.Failure(name, -4, "parameters error");
        }

        channel.StatusLed = state;
        return ReolinkSimulator.Done(name);
    }

    private static JsonObject ZoomFocus(SimulatedChannel channel, string name, int action)
    {
        var reply = Value(name, new JsonObject
        {
            ["ZoomFocus"] = new JsonObject
            {
                ["channel"] = channel.Index,
                ["focus"] = new JsonObject { ["pos"] = 120 },
                ["zoom"] = new JsonObject { ["pos"] = channel.ZoomPosition },
            },
        });
        if (action == 1)
        {
            var (min, max) = channel.ZoomRange!.Value;
            reply["range"] = new JsonObject
            {
                ["ZoomFocus"] = new JsonObject
                {
                    ["focus"] = new JsonObject { ["pos"] = new JsonObject { ["max"] = 248, ["min"] = 0 } },
                    ["zoom"] = new JsonObject { ["pos"] = new JsonObject { ["max"] = max, ["min"] = min } },
                },
            };
        }

        return reply;
    }

    private static JsonObject? StartZoomFocus(SimulatedChannel channel, string name, JsonObject param)
    {
        if (channel.ZoomRange is not var (min, max))
        {
            return null;
        }

        var request = param["ZoomFocus"] as JsonObject;
        var position = request?["pos"]?.GetValue<int>();
        if (request?["op"]?.GetValue<string>() != "ZoomPos" || position is null || position < min || position > max)
        {
            return ReolinkSimulator.Failure(name, -4, "parameters error");
        }

        channel.ZoomPosition = position.Value;
        return ReolinkSimulator.Done(name);
    }

    private static JsonArray Presets(SimulatedChannel channel)
    {
        var presets = new JsonArray();
        foreach (var preset in channel.Presets)
        {
            presets.Add(new JsonObject
            {
                ["channel"] = channel.Index, ["enable"] = Flag(preset.Enabled), ["id"] = preset.Id, ["name"] = preset.Name,
            });
        }

        return presets;
    }

    private static JsonObject? PtzCtrl(SimulatedChannel channel, string name, JsonObject param)
    {
        if (channel.PtzType == 0)
        {
            return null;
        }

        if (param["op"]?.GetValue<string>() != "ToPos")
        {
            return ReolinkSimulator.Done(name);
        }

        var id = param["id"]?.GetValue<int>();
        if (id is null || !channel.Presets.Any(p => p.Id == id && p.Enabled))
        {
            return ReolinkSimulator.Failure(name, -4, "parameters error");
        }

        channel.LastPresetId = id;
        return ReolinkSimulator.Done(name);
    }

    private static JsonObject AudioAlarm(SimulatedChannel channel) => new()
    {
        ["channel"] = channel.Index,
        ["enable"] = 0,
        ["schedule"] = new JsonObject { ["channel"] = channel.Index, ["table"] = new JsonObject { ["MD"] = new string('1', 168) } },
    };

    private static JsonObject AudioAlarmPlay(SimulatedDevice device, string name, JsonObject param)
    {
        var index = param["channel"]?.GetValue<int>() ?? 0;
        var channel = device.Channels.FirstOrDefault(c => c.Index == index);
        if (channel is null || !channel.HasSiren)
        {
            return ReolinkSimulator.Failure(name, -9, "not support");
        }

        switch (param["alarm_mode"]?.GetValue<string>())
        {
            case "manul" when param["manual_switch"]?.GetValue<int>() is 0 or 1:
                channel.SirenSounding = param["manual_switch"]!.GetValue<int>() == 1;
                return ReolinkSimulator.Done(name);
            case "times" when param["times"]?.GetValue<int>() is > 0:
                return ReolinkSimulator.Done(name);
            default:
                return ReolinkSimulator.Failure(name, -4, "parameters error");
        }
    }
}
