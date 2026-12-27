using System.Text.Json.Nodes;
using Reeve.Plugins.TpLink.Protocol;

namespace Reeve.Plugins.TpLink.Devices;

internal sealed class SmartDialect(IDeviceLink link) : IDeviceDialect
{
    private const int MaxChildPages = 16;
    private static readonly KelvinRange UsualKelvins = new(2500, 6500);

    private bool? hasChildren;
    private bool? isMetered;

    public async Task<DeviceReading> ReadAsync(bool withMeters, CancellationToken cancellationToken)
    {
        var info = await AskAsync("get_device_info", null, cancellationToken).ConfigureAwait(false);
        var mac = MacAddress.Normalise(info.Text("mac"))
            ?? throw new TpLinkDamagedReplyException("The device's description carries no MAC address.");
        var model = info.Text("model") ?? "Tapo device";
        var name = info.Base64Text("nickname") ?? model;
        var firmware = info.Text("fw_ver");
        var type = info.Text("type") ?? string.Empty;
        var isOn = info.Flag("device_on");

        if (isOn is { } lit && (info.Integer("brightness") is not null || type.Contains("BULB", StringComparison.OrdinalIgnoreCase)))
        {
            return new DeviceReading(mac, model, name, firmware, DeviceKind.Light, [], ReadLight(info, lit), null);
        }

        var kind = type.Contains("SWITCH", StringComparison.OrdinalIgnoreCase) ? DeviceKind.Switch : DeviceKind.Outlet;
        if (isOn is { } single)
        {
            var meter = withMeters ? await ReadMeterAsync(null, cancellationToken).ConfigureAwait(false) : null;
            return new DeviceReading(mac, model, name, firmware, kind, [new SocketReading(1, name, single)], null, meter);
        }

        if (type.Contains("HUB", StringComparison.OrdinalIgnoreCase))
        {
            throw NotSupported(model);
        }

        var sockets = await ReadSocketsAsync(withMeters, cancellationToken).ConfigureAwait(false);
        return sockets.Count > 0
            ? new DeviceReading(mac, model, name, firmware, kind, sockets, null, MeterReading.Sum([.. sockets.Select(socket => socket.Meter)]))
            : throw NotSupported(model);
    }

    public IReadOnlyList<JsonObject> Translate(DeviceChange change, DeviceReading current)
    {
        if (current.Light is null)
        {
            return
            [
                .. change.Sockets.OrderBy(wanted => wanted.Key).Select(wanted =>
                {
                    var set = Message("set_device_info", new JsonObject { ["device_on"] = wanted.Value });
                    var id = current.Sockets.First(socket => socket.Number == wanted.Key).WireId;
                    return id is null ? set : ForChild(id, set);
                }),
            ];
        }

        var state = new JsonObject { ["device_on"] = change.IsOn == true };
        if (change.Brightness is { } brightness)
        {
            state["brightness"] = brightness;
        }

        if (change.Kelvin is { } kelvin)
        {
            state["color_temp"] = kelvin;
        }

        if (change.Color is { } color)
        {
            state["hue"] = color.Hue;
            state["saturation"] = color.Saturation;
            state["color_temp"] = 0;
        }

        return [Message("set_device_info", state)];
    }

    public async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var reply = await link.AskAsync(message, maySignIn: false, cancellationToken).ConfigureAwait(false);
        Accept(reply);
        if (message.Text("method") == "control_child")
        {
            Accept(reply.Child("result").Child("responseData"));
        }
    }

    private static LightReading ReadLight(JsonObject info, bool isOn)
    {
        var kelvin = info.Integer("color_temp");
        var hue = info.Integer("hue");
        var saturation = info.Integer("saturation");
        var showsWhite = kelvin > 0;
        return new LightReading(
            new LightAbilities(info.Integer("brightness") is not null, hue is not null && saturation is not null, KelvinsOf(info, kelvin)),
            isOn,
            info.Integer("brightness"),
            showsWhite ? kelvin : null,
            !showsWhite && hue is { } shownHue && saturation is { } shownSaturation ? new HueSaturation(shownHue, shownSaturation) : null);
    }

    private static KelvinRange? KelvinsOf(JsonObject info, int? kelvin)
    {
        if (info["color_temp_range"] is JsonArray { Count: 2 } range
            && TpLinkJson.NumberOf(range[0]) is > 0 and < 100_000 and var min
            && TpLinkJson.NumberOf(range[1]) is > 0 and < 100_000 and var max)
        {
            return min < max ? new KelvinRange((int)min, (int)max) : null;
        }

        return kelvin is null ? null : UsualKelvins;
    }

    private async Task<IReadOnlyList<SocketReading>> ReadSocketsAsync(bool withMeters, CancellationToken cancellationToken)
    {
        if (hasChildren == false)
        {
            return [];
        }

        var children = await ReadChildrenAsync(cancellationToken).ConfigureAwait(false);
        var sockets = new List<SocketReading>();
        foreach (var (child, index) in children.Select((child, index) => (child, index)))
        {
            if (child.Flag("device_on") is not { } isOn || child.Text("device_id") is not { } id)
            {
                continue;
            }

            var number = child.Integer("position") ?? index + 1;
            var meter = withMeters ? await ReadMeterAsync(id, cancellationToken).ConfigureAwait(false) : null;
            sockets.Add(new SocketReading(number, child.Base64Text("nickname") ?? $"Socket {number}", isOn, id, meter));
        }

        return sockets.DistinctBy(socket => socket.Number).Count() == sockets.Count
            ? sockets
            : throw new TpLinkDamagedReplyException("The strip names two sockets with the same number.");
    }

    private async Task<List<JsonObject>> ReadChildrenAsync(CancellationToken cancellationToken)
    {
        var children = new List<JsonObject>();
        try
        {
            for (var page = 0; page < MaxChildPages; page++)
            {
                var part = await AskAsync("get_child_device_list", new JsonObject { ["start_index"] = children.Count }, cancellationToken).ConfigureAwait(false);
                hasChildren = true;
                var before = children.Count;
                children.AddRange(part.Items("child_device_list"));
                if (children.Count == before || children.Count >= (part.Integer("sum") ?? 0))
                {
                    break;
                }
            }
        }
        catch (TpLinkRefusedException) when (hasChildren is null)
        {
            hasChildren = false;
        }

        return children;
    }

    private async Task<MeterReading?> ReadMeterAsync(string? childId, CancellationToken cancellationToken)
    {
        if (isMetered == false)
        {
            return null;
        }

        var both = Message("multipleRequest", new JsonObject
        {
            ["requests"] = new JsonArray(Message("get_energy_usage", null), Message("get_emeter_data", null)),
        });
        JsonObject? result;
        try
        {
            result = Accept(await link.AskAsync(childId is null ? both : ForChild(childId, both), maySignIn: true, cancellationToken).ConfigureAwait(false));
            if (childId is not null)
            {
                result = Accept(result.Child("responseData"));
            }
        }
        catch (TpLinkRefusedException)
        {
            isMetered ??= false;
            return null;
        }

        var usage = PartOf(result, "get_energy_usage");
        var meter = PartOf(result, "get_emeter_data");
        if (usage is null && meter is null)
        {
            isMetered ??= false;
            return null;
        }

        isMetered = true;
        return new MeterReading(
            (meter.Number("power_mw") ?? usage.Number("current_power")) / 1000,
            meter.Number("voltage_mv") / 1000,
            meter.Number("current_ma") / 1000,
            usage.Number("today_energy"));
    }

    private static JsonObject? PartOf(JsonObject? result, string method)
    {
        var part = result.Items("responses").FirstOrDefault(response => response.Text("method") == method);
        return part.Integer("error_code") == 0 ? part.Child("result") : null;
    }

    private async Task<JsonObject> AskAsync(string method, JsonObject? arguments, CancellationToken cancellationToken) =>
        Accept(await link.AskAsync(Message(method, arguments), maySignIn: true, cancellationToken).ConfigureAwait(false))
            ?? throw new TpLinkDamagedReplyException($"The device's answer to {method} carries no result.");

    private static JsonObject? Accept(JsonObject? reply)
    {
        if (reply.Integer("error_code") is not { } code)
        {
            throw new TpLinkDamagedReplyException("The device's answer carries no error code.");
        }

        return code == 0 ? reply.Child("result") : throw new TpLinkRefusedException(code);
    }

    private static JsonObject ForChild(string id, JsonObject message) =>
        Message("control_child", new JsonObject { ["device_id"] = id, ["requestData"] = message });

    private static JsonObject Message(string method, JsonObject? arguments)
    {
        var message = new JsonObject { ["method"] = method };
        if (arguments is not null)
        {
            message["params"] = arguments;
        }

        return message;
    }

    private static TpLinkUnusableException NotSupported(string model) =>
        new($"{model} is not a plug, strip, switch, dimmer or light, which is all this plugin supports.");
}
