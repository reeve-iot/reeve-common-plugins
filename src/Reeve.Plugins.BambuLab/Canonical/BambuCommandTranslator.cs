using System.Globalization;
using Reeve.Contracts.Devices.Canonical;
using Reeve.Plugins.BambuLab.Protocol;

namespace Reeve.Plugins.BambuLab.Canonical;

internal static class BambuCommandTranslator
{
    public static IReadOnlyList<BambuRequest> Translate(
        BambuLabConfig config, PrinterSnapshot snapshot, BambuRequests requests, string deviceSourceId, DeviceCommand command)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (snapshot.SignatureRequired)
        {
            throw new InvalidOperationException(
                "The printer accepts only signed commands, so the command was not sent. Turn on LAN Only Mode and " +
                "Developer Mode on the printer's screen to control it from Reeve.");
        }

        if (command.Values.Count == 0)
        {
            throw new InvalidOperationException("The command carries no value, so nothing was sent.");
        }

        var serial = config.Serial;
        if (deviceSourceId == BambuDevices.Printer(serial))
        {
            return command.Values.Select(value => Printer(snapshot, requests, value)).ToList();
        }

        if (deviceSourceId == BambuDevices.ChamberLight(serial) && snapshot.ChamberLight is not null)
        {
            return command.Values.SelectMany(value => Light(snapshot, requests, value)).ToList();
        }

        foreach (var fan in snapshot.Fans)
        {
            if (deviceSourceId == BambuDevices.Fan(serial, fan.Fan))
            {
                return [Fan(requests, fan.Fan, command)];
            }
        }

        throw new InvalidOperationException($"Device '{deviceSourceId}' of this printer takes no commands, so nothing was sent.");
    }

    private static BambuRequest Printer(PrinterSnapshot snapshot, BambuRequests requests, DeviceCommandValue value)
    {
        if (value.Key == BambuKeys.Command && value.Kind == CapabilityKind.Enum)
        {
            return value.TokenValue switch
            {
                ApplianceCommandTokens.Pause => requests.Print("pause"),
                ApplianceCommandTokens.Resume => requests.Print("resume"),
                ApplianceCommandTokens.Stop => requests.Print("stop"),
                _ => throw new InvalidOperationException(
                    $"The printer has no '{value.TokenValue}' command: a print is started from the slicer or the printer's " +
                    "screen. Nothing was sent."),
            };
        }

        if (value.Key == BambuKeys.Mode && value.Kind == CapabilityKind.OpenEnum && value.TextValue is { } profile)
        {
            return BambuSpeedProfiles.Level(profile) is { } level
                ? requests.PrintSpeed(level)
                : throw new InvalidOperationException(
                    $"'{profile}' is not a speed the printer knows ({string.Join(", ", BambuSpeedProfiles.All)}). Nothing was sent.");
        }

        if (value.Kind == CapabilityKind.Number && value.NumberValue is { } degrees)
        {
            foreach (var zone in snapshot.Zones)
            {
                if (value.Key == CanonicalPropertyKey.Format(BambuKeys.ChannelPath, zone.Channel, BambuKeys.TargetTemperature))
                {
                    return TargetTemperature(requests, zone, degrees);
                }
            }
        }

        throw Unsupported(value);
    }

    private static BambuRequest TargetTemperature(BambuRequests requests, TemperatureZone zone, double degrees)
    {
        if (zone.SetGcode is null)
        {
            throw new InvalidOperationException(
                $"The printer does not let Reeve set the {zone.Label.ToLowerInvariant()} temperature. Nothing was sent.");
        }

        if (degrees < 0 || degrees > zone.Maximum)
        {
            throw new InvalidOperationException(
                $"The {zone.Label.ToLowerInvariant()} temperature must be from 0 to " +
                $"{zone.Maximum.ToString(CultureInfo.InvariantCulture)} °C. Nothing was sent.");
        }

        var whole = (int)Math.Round(degrees);
        return requests.Gcode($"{zone.SetGcode} S{whole.ToString(CultureInfo.InvariantCulture)}");
    }

    private static IEnumerable<BambuRequest> Light(PrinterSnapshot snapshot, BambuRequests requests, DeviceCommandValue value)
    {
        if (value.Key != BambuKeys.LightIsOn || value.Kind != CapabilityKind.Toggle || value.BoolValue is not { } on)
        {
            throw Unsupported(value);
        }

        yield return requests.Led("chamber_light", on);
        if (snapshot.HasSecondChamberLight)
        {
            yield return requests.Led("chamber_light2", on);
        }
    }

    private static BambuRequest Fan(BambuRequests requests, BambuFan fan, DeviceCommand command)
    {
        bool? on = null;
        double? percent = null;
        foreach (var value in command.Values)
        {
            if (value.Key == BambuKeys.FanIsOn && value.Kind == CapabilityKind.Toggle && value.BoolValue is { } toggle)
            {
                on = toggle;
            }
            else if (value.Key == BambuKeys.FanPercent && value.Kind == CapabilityKind.Number && value.NumberValue is { } number)
            {
                percent = number;
            }
            else
            {
                throw Unsupported(value);
            }
        }

        if (percent is < 0 or > 100)
        {
            throw new InvalidOperationException("The fan speed must be from 0 to 100 %. Nothing was sent.");
        }

        var target = on == false ? 0 : percent ?? 100;
        var stepped = (int)Math.Round(target / 10.0) * 10;
        var pwm = (int)Math.Ceiling(255 * stepped / 100.0);
        var index = fan switch
        {
            BambuFan.PartCooling => 1,
            BambuFan.Auxiliary => 2,
            _ => 3,
        };
        return requests.Gcode(
            $"M106 P{index.ToString(CultureInfo.InvariantCulture)} S{pwm.ToString(CultureInfo.InvariantCulture)}");
    }

    private static InvalidOperationException Unsupported(DeviceCommandValue value) =>
        new($"The printer cannot set '{value.Key}', so nothing was sent.");
}
