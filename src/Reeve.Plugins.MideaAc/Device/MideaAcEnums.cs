namespace Reeve.Plugins.MideaAc.Device;

internal enum MideaOperationMode : byte
{
    Auto = 1,
    Cool = 2,
    Dry = 3,
    Heat = 4,
    FanOnly = 5,
    SmartDry = 6,
}

internal enum MideaFanSpeed : byte
{
    Silent = 20,
    Low = 40,
    Medium = 60,
    High = 80,
    Max = 100,
    Auto = 102,
}

internal enum MideaSwingMode : byte
{
    Off = 0x0,
    Horizontal = 0x3,
    Vertical = 0xC,
    Both = 0xF,
}
