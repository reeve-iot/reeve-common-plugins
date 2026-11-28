namespace Reeve.Plugins.MideaAc.Protocol;

internal enum MideaFrameType : byte
{
    Control = 0x02,
    Query = 0x03,
    Report = 0x04,
}
