namespace Reeve.Plugins.MideaAc.Device;

internal static class MideaAcCommands
{
    public const byte QueryState = 0x41;
    public const byte SetState = 0x40;
    public const byte QueryCapabilities = 0xB5;

    public const byte StateResponseId = 0xC0;
    public const byte CapabilitiesResponseId = 0xB5;

    private const byte ControlSourceApp = 0x02;

    private const byte BeepFlag = 0x40;

    public static ReadOnlySpan<byte> QueryStateBody =>
    [
        0x81, 0x00, 0xFF, 0x03, 0xFF, 0x00,
        0x02,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x03,
    ];

    public static ReadOnlySpan<byte> QueryCapabilitiesBody => [0x01, 0x00];

    public static byte[] BuildSetStateBody(MideaAcSetpoint setpoint)
    {
        ArgumentNullException.ThrowIfNull(setpoint);

        var (temperature, temperatureAlt) = EncodeTemperature(setpoint.TargetTemperature);

        return
        [
            (byte)(ControlSourceApp | (setpoint.Beep ? BeepFlag : 0) | (setpoint.PowerOn ? 0x01 : 0)),

            (byte)(temperature | (((byte)setpoint.Mode & 0x07) << 5)),

            setpoint.FanSpeed,

            0x7F, 0x7F, 0x00,

            (byte)(0x30 | (setpoint.SwingMode & 0x3F)),

            (byte)(setpoint.Turbo ? 0x20 : 0),

            (byte)(setpoint.Eco ? 0x80 : 0),

            (byte)((setpoint.Sleep ? 0x01 : 0) | (setpoint.Turbo ? 0x02 : 0) | (setpoint.Fahrenheit ? 0x04 : 0)),

            0x00, 0x00, 0x00, 0x00,
            0x00, 0x00, 0x00,

            temperatureAlt,

            0x00,
            0x00,

            (byte)(setpoint.FreezeProtection ? 0x80 : 0),

            0x00,
            0x00,
        ];
    }

    public static ReadOnlySpan<byte> ToggleDisplayBody =>
    [
        ControlSourceApp,
        0x00, 0xFF, 0x02,
        0x00, 0x02, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
        0x00, 0x00, 0x00, 0x00,
    ];

    private static (byte Primary, byte Alternate) EncodeTemperature(double target)
    {
        var integral = (int)Math.Truncate(target);
        var hasHalf = Math.Abs(target - integral) > 0.001;

        byte primary;
        byte alternate;

        if (integral is >= 17 and <= 30)
        {
            primary = (byte)((integral - 16) & 0x0F);
            alternate = 0;
        }
        else
        {
            primary = 0;
            alternate = (byte)((integral - 12) & 0x1F);
        }

        if (hasHalf)
        {
            primary |= 0x10;
        }

        return (primary, alternate);
    }
}

internal sealed record MideaAcSetpoint
{
    public required bool PowerOn { get; init; }

    public required MideaOperationMode Mode { get; init; }

    public required double TargetTemperature { get; init; }

    public required byte FanSpeed { get; init; }

    public required byte SwingMode { get; init; }

    public bool Eco { get; init; }

    public bool Turbo { get; init; }

    public bool Sleep { get; init; }

    public bool FreezeProtection { get; init; }

    public bool Fahrenheit { get; init; }

    public bool Beep { get; init; }

    public static MideaAcSetpoint FromState(MideaAcState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        return new MideaAcSetpoint
        {
            PowerOn = state.PowerOn,

            Mode = state.OperationMode ?? MideaOperationMode.FanOnly,
            TargetTemperature = state.TargetTemperature,
            FanSpeed = state.RawFanSpeed,
            SwingMode = state.RawSwingMode,
            Eco = state.Eco,
            Turbo = state.Turbo,
            Sleep = state.Sleep,
            FreezeProtection = state.FreezeProtection ?? false,
            Fahrenheit = state.Fahrenheit,
            Beep = false,
        };
    }
}
