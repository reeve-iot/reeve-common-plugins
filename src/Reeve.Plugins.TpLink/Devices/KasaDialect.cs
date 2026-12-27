using System.Globalization;
using System.Text.Json.Nodes;
using Reeve.Plugins.TpLink.Protocol;

namespace Reeve.Plugins.TpLink.Devices;

internal sealed class KasaDialect(IDeviceLink link) : IDeviceDialect
{
    private const string BulbService = "smartlife.iot.smartbulb.lightingservice";
    private const string StripService = "smartlife.iot.lightStrip";
    private const string DimmerService = "smartlife.iot.dimmer";
    private const int ShortChildIdLength = 2;

    public async Task<DeviceReading> ReadAsync(bool withMeters, CancellationToken cancellationToken)
    {
        var info = Reply(
            await link.AskAsync(Message("system", "get_sysinfo", []), maySignIn: true, cancellationToken).ConfigureAwait(false),
            "system", "get_sysinfo");
        var mac = MacAddress.Normalise(info.Text("mac") ?? info.Text("mic_mac"))
            ?? throw new TpLinkDamagedReplyException("The device's description carries no MAC address.");
        var model = info.Text("model") ?? "Kasa device";
        var name = info.Text("alias") ?? model;
        var firmware = info.Text("sw_ver");
        var type = info.Text("type") ?? info.Text("mic_type") ?? string.Empty;

        if (type.Contains("BULB", StringComparison.OrdinalIgnoreCase))
        {
            return new DeviceReading(mac, model, name, firmware, DeviceKind.Light, [], ReadBulb(info, model), null);
        }

        if (!type.Contains("PLUGSWITCH", StringComparison.OrdinalIgnoreCase))
        {
            throw new TpLinkUnusableException($"{model} is not a plug, switch, dimmer or light, which is all this plugin supports.");
        }

        if (info.Integer("brightness") is { } brightness)
        {
            var dimmer = new LightReading(new LightAbilities(true, false, null), RequireOn(info, "relay_state"), brightness, null, null, DimmerService);
            return new DeviceReading(mac, model, name, firmware, DeviceKind.Light, [], dimmer, null);
        }

        var kind = (info.Text("dev_name") ?? string.Empty).Contains("Switch", StringComparison.OrdinalIgnoreCase) ? DeviceKind.Switch : DeviceKind.Outlet;
        var metered = withMeters && kind == DeviceKind.Outlet && (info.Text("feature") ?? string.Empty).Contains("ENE", StringComparison.Ordinal);
        var sockets = ReadSockets(info, name);
        if (sockets is not [{ WireId: null }])
        {
            sockets = await MeterSocketsAsync(sockets, metered, cancellationToken).ConfigureAwait(false);
            return new DeviceReading(mac, model, name, firmware, kind, sockets, null, MeterReading.Sum([.. sockets.Select(socket => socket.Meter)]));
        }

        var meter = metered ? await ReadMeterAsync(null, cancellationToken).ConfigureAwait(false) : null;
        return new DeviceReading(mac, model, name, firmware, kind, sockets, null, meter);
    }

    public IReadOnlyList<JsonObject> Translate(DeviceChange change, DeviceReading current)
    {
        if (current.Light is not { } light)
        {
            return TranslateSockets(change, current);
        }

        if (light.Service == DimmerService)
        {
            return TranslateDimmer(change);
        }

        var state = new JsonObject { ["ignore_default"] = 1, ["on_off"] = change.IsOn == true ? 1 : 0 };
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

        return [light.Service == StripService ? Message(StripService, "set_light_state", state) : Message(BulbService, "transition_light_state", state)];
    }

    public async Task SendAsync(JsonObject message, CancellationToken cancellationToken)
    {
        var reply = await link.AskAsync(message, maySignIn: false, cancellationToken).ConfigureAwait(false);
        foreach (var (service, methods) in message.Where(entry => entry.Key != "context"))
        {
            foreach (var (method, _) in methods!.AsObject())
            {
                Reply(reply, service, method);
            }
        }
    }

    private static LightReading ReadBulb(JsonObject info, string model)
    {
        var state = info.Child("light_state")
            ?? throw new TpLinkDamagedReplyException("The lamp's description carries no light state.");
        var isOn = RequireOn(state, "on_off");
        var shade = isOn ? state : state.Child("dft_on_state");
        var colours = info.Flag("is_color") == true;
        var kelvins = info.Flag("is_variable_color_temp") == true ? KasaKelvins.Of(model) : null;
        var kelvin = shade.Integer("color_temp");
        var showsWhite = kelvin > 0;
        return new LightReading(
            new LightAbilities(info.Flag("is_dimmable") == true, colours, kelvins),
            isOn,
            shade.Integer("brightness"),
            kelvins is not null && showsWhite ? kelvin : null,
            colours && !showsWhite && shade.Integer("hue") is { } hue && shade.Integer("saturation") is { } saturation
                ? new HueSaturation(hue, saturation)
                : null,
            info.Integer("length") > 0 ? StripService : BulbService);
    }

    private static IReadOnlyList<SocketReading> ReadSockets(JsonObject info, string name)
    {
        var children = info.Items("children").ToList();
        if (children.Count == 0)
        {
            return [new SocketReading(1, name, RequireOn(info, "relay_state"))];
        }

        var sockets = children.Select(child => ReadSocket(child, info.Text("deviceId") ?? string.Empty)).ToList();
        return sockets.DistinctBy(socket => socket.Number).Count() == sockets.Count
            ? sockets
            : throw new TpLinkDamagedReplyException("The strip names two sockets with the same number.");
    }

    private static SocketReading ReadSocket(JsonObject child, string deviceId)
    {
        var id = child.Text("id") ?? string.Empty;
        if (id.Length < ShortChildIdLength
            || !int.TryParse(id[^ShortChildIdLength..], NumberStyles.None, CultureInfo.InvariantCulture, out var index))
        {
            throw new TpLinkDamagedReplyException("A socket of the strip has no usable number.");
        }

        var number = index + 1;
        return new SocketReading(
            number, child.Text("alias") ?? $"Socket {number}", RequireOn(child, "state"), id.Length == ShortChildIdLength ? deviceId + id : id);
    }

    private static List<JsonObject> TranslateSockets(DeviceChange change, DeviceReading current)
    {
        var messages = new List<JsonObject>();
        foreach (var group in change.Sockets.GroupBy(wanted => wanted.Value))
        {
            var message = Message("system", "set_relay_state", new JsonObject { ["state"] = group.Key ? 1 : 0 });
            var ids = current.Sockets.Where(socket => group.Any(wanted => wanted.Key == socket.Number)).Select(socket => socket.WireId).OfType<string>().ToList();
            messages.Add(ids.Count == 0 ? message : ForChildren(message, ids));
        }

        return messages;
    }

    private static List<JsonObject> TranslateDimmer(DeviceChange change)
    {
        var messages = new List<JsonObject>();
        if (change.Brightness is { } brightness)
        {
            messages.Add(Message(DimmerService, "set_brightness", new JsonObject { ["brightness"] = brightness }));
        }

        messages.Add(Message("system", "set_relay_state", new JsonObject { ["state"] = change.IsOn == true ? 1 : 0 }));
        return messages;
    }

    private async Task<IReadOnlyList<SocketReading>> MeterSocketsAsync(
        IReadOnlyList<SocketReading> sockets, bool metered, CancellationToken cancellationToken)
    {
        if (!metered)
        {
            return sockets;
        }

        var read = new List<SocketReading>();
        foreach (var socket in sockets)
        {
            read.Add(socket with { Meter = await ReadMeterAsync(socket.WireId, cancellationToken).ConfigureAwait(false) });
        }

        return read;
    }

    private async Task<MeterReading?> ReadMeterAsync(string? childId, CancellationToken cancellationToken)
    {
        var message = Message("emeter", "get_realtime", []);
        try
        {
            var meter = Reply(
                await link.AskAsync(childId is null ? message : ForChildren(message, [childId]), maySignIn: true, cancellationToken).ConfigureAwait(false),
                "emeter", "get_realtime");
            return new MeterReading(
                Scaled(meter, "power_mw", "power"),
                Scaled(meter, "voltage_mv", "voltage"),
                Scaled(meter, "current_ma", "current"),
                meter.Number("total_wh") ?? meter.Number("total") * 1000);
        }
        catch (TpLinkRefusedException)
        {
            return null;
        }
    }

    private static double? Scaled(JsonObject meter, string thousandths, string whole) => meter.Number(thousandths) / 1000 ?? meter.Number(whole);

    private static bool RequireOn(JsonObject from, string name) =>
        from.Flag(name) ?? throw new TpLinkDamagedReplyException($"The device's description carries no {name}.");

    private static JsonObject ForChildren(JsonObject message, IEnumerable<string> ids)
    {
        message["context"] = new JsonObject { ["child_ids"] = new JsonArray([.. ids.Select(id => (JsonNode)id)]) };
        return message;
    }

    private static JsonObject Message(string service, string method, JsonObject arguments) =>
        new() { [service] = new JsonObject { [method] = arguments } };

    private static JsonObject Reply(JsonObject reply, string service, string method)
    {
        var answers = reply.Child(service);
        var answer = answers.Child(method) ?? answers ?? reply;
        if (answer.Integer("err_code") is { } code && code != 0)
        {
            throw new TpLinkRefusedException(code);
        }

        return answers.Child(method)
            ?? throw new TpLinkDamagedReplyException($"The device's answer has no part for {method}.");
    }
}
