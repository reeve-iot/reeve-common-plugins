using System.Globalization;

namespace Reeve.Plugins.MideaAc.Device;

internal sealed record MideaAcState
{
    public const int MinimumPayloadLength = 17;

    public required bool PowerOn { get; init; }

    public required double TargetTemperature { get; init; }

    public MideaOperationMode? OperationMode { get; init; }

    public required byte RawOperationMode { get; init; }

    public MideaFanSpeed? FanSpeed { get; init; }

    public required byte RawFanSpeed { get; init; }

    public MideaSwingMode? SwingMode { get; init; }

    public required byte RawSwingMode { get; init; }

    public double? IndoorTemperature { get; init; }

    public double? OutdoorTemperature { get; init; }

    public required bool Eco { get; init; }

    public required bool Turbo { get; init; }

    public required bool Sleep { get; init; }

    public required bool DisplayOn { get; init; }

    public required bool Fahrenheit { get; init; }

    public bool? FreezeProtection { get; init; }

    public required bool FilterAlert { get; init; }

    public required byte ErrorCode { get; init; }

    public static bool TryParse(ReadOnlySpan<byte> payload, out MideaAcState? state, out string? error)
    {
        state = null;

        if (payload.Length < MinimumPayloadLength)
        {
            error = $"State payload is {payload.Length} bytes, minimum is {MinimumPayloadLength}.";
            return false;
        }

        if (payload[0] != MideaAcCommands.StateResponseId)
        {
            error = $"Payload starts with 0x{payload[0]:X2}, expected 0x{MideaAcCommands.StateResponseId:X2}.";
            return false;
        }

        var fahrenheit = (payload[10] & 0x04) != 0;

        var target = ((payload[2] & 0x0F) + 16.0) + ((payload[2] & 0x10) != 0 ? 0.5 : 0.0);

        var alternateTarget = payload[13] & 0x1F;
        if (alternateTarget != 0)
        {
            target = alternateTarget + 12.0 + ((payload[2] & 0x10) != 0 ? 0.5 : 0.0);
        }

        var rawMode = (byte)((payload[2] >> 5) & 0x07);
        var rawFan = (byte)(payload[3] & 0x7F);
        var rawSwing = (byte)(payload[7] & 0x0F);

        var turbo = (payload[8] & 0x20) != 0 || (payload[10] & 0x02) != 0;

        state = new MideaAcState
        {
            PowerOn = (payload[1] & 0x01) != 0,
            TargetTemperature = target,
            OperationMode = Known<MideaOperationMode>(rawMode),
            RawOperationMode = rawMode,
            FanSpeed = Known<MideaFanSpeed>(rawFan),
            RawFanSpeed = rawFan,
            SwingMode = Known<MideaSwingMode>(rawSwing),
            RawSwingMode = rawSwing,
            IndoorTemperature = ParseTemperature(payload[11], (payload[15] & 0x0F) / 10.0, fahrenheit),
            OutdoorTemperature = ParseTemperature(payload[12], (payload[15] >> 4) / 10.0, fahrenheit),
            Eco = (payload[9] & 0x10) != 0,
            Turbo = turbo,
            Sleep = (payload[10] & 0x01) != 0,

            DisplayOn = payload[14] != 0x70,
            Fahrenheit = fahrenheit,
            FilterAlert = (payload[13] & 0x20) != 0,
            ErrorCode = payload[16],
            FreezeProtection = payload.Length > 21 ? (payload[21] & 0x80) != 0 : null,
        };

        error = null;
        return true;
    }

    private static double? ParseTemperature(byte raw, double decimals, bool fahrenheit)
    {
        if (raw == 0xFF)
        {
            return null;
        }

        var temperature = (raw - 50) / 2.0;

        if (!fahrenheit && decimals > 0)
        {
            return Math.Truncate(temperature) + (temperature >= 0 ? decimals : -decimals);
        }

        if (decimals >= 0.5)
        {
            return Math.Truncate(temperature) + (temperature >= 0 ? 0.5 : -0.5);
        }

        return temperature;
    }

    private static T? Known<T>(byte value) where T : struct, Enum =>
        Enum.IsDefined(typeof(T), value) ? (T)Enum.ToObject(typeof(T), value) : null;

    public override string ToString() =>
        string.Create(CultureInfo.InvariantCulture,
            $"MideaAcState {{ Power = {PowerOn}, Mode = {OperationMode?.ToString() ?? $"raw:{RawOperationMode}"}, " +
            $"Target = {TargetTemperature}, Fan = {FanSpeed?.ToString() ?? $"raw:{RawFanSpeed}"}, " +
            $"Swing = {SwingMode?.ToString() ?? $"raw:{RawSwingMode}"}, Indoor = {IndoorTemperature?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}, " +
            $"Outdoor = {OutdoorTemperature?.ToString(CultureInfo.InvariantCulture) ?? "n/a"}, Eco = {Eco}, Turbo = {Turbo}, " +
            $"Sleep = {Sleep}, Display = {DisplayOn}, Error = {ErrorCode} }}");
}
