namespace Reeve.Plugins.Broadlink.Canonical;

internal static class BroadlinkKeys
{
    public const string SendCommand = "broadlink.send_command";
    public const string SendCode = "broadlink.send_code";
    public const string Light = "broadlink.light";
    public const string AirQuality = "broadlink.air_quality";
    public const string Noise = "broadlink.noise";
    public const string Overload = "broadlink.overload";

    public const string Power = "power";
    public const string Voltage = "voltage";
    public const string Current = "current";
    public const string Energy = "energy";
    public const string Temperature = "temperature";
    public const string Humidity = "humidity";
    public const string Pm1 = "pm1";
    public const string Pm25 = "pm25";
    public const string Pm10 = "pm10";

    public const string OutletChannels = "outlet.channels";

    public static string ChannelState(int channel) => channel == 1 ? "state" : $"state_l{channel}";
}
