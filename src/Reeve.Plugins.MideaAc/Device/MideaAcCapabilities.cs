using System.Globalization;

namespace Reeve.Plugins.MideaAc.Device;

internal sealed record MideaAcCapabilities
{
    public const double DefaultMinTargetTemperature = 16;

    public const double DefaultMaxTargetTemperature = 30;

    public required IReadOnlySet<MideaOperationMode> SupportedModes { get; init; }

    public required IReadOnlySet<MideaFanSpeed> SupportedFanSpeeds { get; init; }

    public required bool SupportsVerticalSwing { get; init; }

    public required bool SupportsHorizontalSwing { get; init; }

    public required bool SupportsEco { get; init; }

    public required bool SupportsTurbo { get; init; }

    public required bool SupportsFreezeProtection { get; init; }

    public required bool SupportsDisplayControl { get; init; }

    public required bool SupportsEnergyStatistics { get; init; }

    public required bool SupportsHumidity { get; init; }

    public required bool SupportsAuxElectricHeat { get; init; }

    public required bool SupportsSelfClean { get; init; }

    public required bool SupportsFilterReminder { get; init; }

    public required double MinTargetTemperature { get; init; }

    public required double MaxTargetTemperature { get; init; }

    public required bool TemperatureRangeCameFromDevice { get; init; }

    public required IReadOnlyList<ushort> UnknownCapabilityIds { get; init; }

    public static bool TryParse(ReadOnlySpan<byte> payload, out MideaAcCapabilities? capabilities, out string? error)
    {
        capabilities = null;

        if (payload.Length < 2)
        {
            error = $"Capabilities payload is {payload.Length} bytes, too short to carry a count.";
            return false;
        }

        if (payload[0] != MideaAcCommands.CapabilitiesResponseId)
        {
            error = $"Payload starts with 0x{payload[0]:X2}, expected 0x{MideaAcCommands.CapabilitiesResponseId:X2}.";
            return false;
        }

        var declaredCount = payload[1];
        var cursor = 2;

        var modes = new HashSet<MideaOperationMode>();
        var fans = new HashSet<MideaFanSpeed>();
        var unknown = new List<ushort>();

        bool verticalSwing = false, horizontalSwing = false;
        bool eco = false, turbo = false, freeze = false, display = false;
        bool energy = false, humidity = false, auxHeat = false, selfClean = false, filter = false;
        bool sawFanCapability = false;
        double? min = null, max = null;

        for (var i = 0; i < declaredCount; i++)
        {
            if (cursor + 3 > payload.Length)
            {
                break;
            }

            var id = (ushort)(payload[cursor] | (payload[cursor + 1] << 8));
            var size = payload[cursor + 2];

            if (size == 0)
            {
                cursor += 3;
                continue;
            }

            if (cursor + 3 + size > payload.Length)
            {
                break;
            }

            var value = payload.Slice(cursor + 3, size);
            var first = value[0];

            switch (id)
            {
                case 0x0212:
                    eco = first is 1 or 2;
                    break;

                case 0x0213:
                    freeze = first == 1;
                    break;

                case 0x0214:
                    if (first is 1 or 2 or 4 or 6 or 7 or 9 or 10 or 11 or 12 or 13)
                    {
                        modes.Add(MideaOperationMode.Heat);
                    }

                    if (first is 0 or 1 or 3 or 4 or 5 or 6 or 7 or 8 or 9 or 11 or 13 or 14 or 15)
                    {
                        modes.Add(MideaOperationMode.Cool);
                    }

                    if (first is 0 or 1 or 5 or 6 or 9 or 11 or 13 or 14 or 15)
                    {
                        modes.Add(MideaOperationMode.Dry);
                    }

                    if (first is 0 or 1 or 2 or 7 or 8 or 9 or 13 or 14)
                    {
                        modes.Add(MideaOperationMode.Auto);
                    }

                    break;

                case 0x0215:
                    horizontalSwing = first is 1 or 3;
                    verticalSwing = first is 0 or 1;
                    break;

                case 0x0216:
                    energy = first is 2 or 3 or 4 or 5;
                    break;

                case 0x0217:
                    filter = first is 1 or 2 or 3 or 4;
                    break;

                case 0x0219:
                    auxHeat = first == 1;
                    break;

                case 0x021A:
                    turbo = first is 0 or 1 or 3;
                    break;

                case 0x021F:
                    humidity = first is 1 or 2 or 3;
                    break;

                case 0x0224:
                    display = first is 1 or 2 or 100;
                    break;

                case 0x0225:
                    if (size >= 6)
                    {
                        min = new[] { value[0], value[2], value[4] }.Min() * 0.5;
                        max = new[] { value[1], value[3], value[5] }.Max() * 0.5;
                    }

                    break;

                case 0x0039:
                    selfClean = first == 1;
                    break;

                case 0x0210:
                    sawFanCapability = true;
                    if (first is 6 or 9)
                    {
                        fans.Add(MideaFanSpeed.Silent);
                    }

                    if (first is 3 or 4 or 5 or 6 or 7 or 9)
                    {
                        fans.Add(MideaFanSpeed.Low);
                        fans.Add(MideaFanSpeed.High);
                    }

                    if (first is 5 or 6 or 7)
                    {
                        fans.Add(MideaFanSpeed.Medium);
                    }

                    if (first is 4 or 5 or 6 or 9)
                    {
                        fans.Add(MideaFanSpeed.Auto);
                    }

                    break;

                default:
                    unknown.Add(id);
                    break;
            }

            cursor += 3 + size;
        }

        modes.Add(MideaOperationMode.FanOnly);

        if (!sawFanCapability)
        {
            fans.Add(MideaFanSpeed.Low);
            fans.Add(MideaFanSpeed.Medium);
            fans.Add(MideaFanSpeed.High);
            fans.Add(MideaFanSpeed.Auto);
        }

        capabilities = new MideaAcCapabilities
        {
            SupportedModes = modes,
            SupportedFanSpeeds = fans,
            SupportsVerticalSwing = verticalSwing,
            SupportsHorizontalSwing = horizontalSwing,
            SupportsEco = eco,
            SupportsTurbo = turbo,
            SupportsFreezeProtection = freeze,
            SupportsDisplayControl = display,
            SupportsEnergyStatistics = energy,
            SupportsHumidity = humidity,
            SupportsAuxElectricHeat = auxHeat,
            SupportsSelfClean = selfClean,
            SupportsFilterReminder = filter,
            MinTargetTemperature = min ?? DefaultMinTargetTemperature,
            MaxTargetTemperature = max ?? DefaultMaxTargetTemperature,
            TemperatureRangeCameFromDevice = min is not null,
            UnknownCapabilityIds = unknown,
        };

        error = null;
        return true;
    }

    public string Fingerprint => string.Create(CultureInfo.InvariantCulture,
        $"modes=[{string.Join(",", SupportedModes.Select(m => (int)m).Order())}];" +
        $"fans=[{string.Join(",", SupportedFanSpeeds.Select(f => (int)f).Order())}];" +
        $"swingV={SupportsVerticalSwing};swingH={SupportsHorizontalSwing};eco={SupportsEco};" +
        $"turbo={SupportsTurbo};freeze={SupportsFreezeProtection};display={SupportsDisplayControl};" +
        $"energy={SupportsEnergyStatistics};humidity={SupportsHumidity};aux={SupportsAuxElectricHeat};" +
        $"selfClean={SupportsSelfClean};filter={SupportsFilterReminder};" +
        $"min={MinTargetTemperature};max={MaxTargetTemperature};fromDevice={TemperatureRangeCameFromDevice};" +
        $"unknown=[{string.Join(",", UnknownCapabilityIds.Order())}]");

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture,
            $"MideaAcCapabilities {{ Modes = [{string.Join(", ", SupportedModes)}], " +
            $"Fan = [{string.Join(", ", SupportedFanSpeeds)}], SwingV = {SupportsVerticalSwing}, " +
            $"SwingH = {SupportsHorizontalSwing}, Eco = {SupportsEco}, Turbo = {SupportsTurbo}, " +
            $"Freeze = {SupportsFreezeProtection}, Display = {SupportsDisplayControl}, " +
            $"Energy = {SupportsEnergyStatistics}, Range = {MinTargetTemperature}-{MaxTargetTemperature} " +
            $"({(TemperatureRangeCameFromDevice ? "device" : "default")}) }}");
}
