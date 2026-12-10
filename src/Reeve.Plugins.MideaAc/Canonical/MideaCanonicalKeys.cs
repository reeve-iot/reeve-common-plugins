namespace Reeve.Plugins.MideaAc.Canonical;

internal static class MideaCanonicalKeys
{
    public const string Mode = "climate.mode";
    public const string TargetTemperature = "climate.targetTemperature";
    public const string CurrentTemperature = "climate.currentTemperature";
    public const string FanMode = "climate.fanMode";
    public const string SwingMode = "climate.swingMode";
    public const string SwingHorizontalMode = "climate.swingHorizontalMode";
    public const string Preset = "climate.preset";

    public static class Vendor
    {
        public const string OutdoorTemperature = "midea.outdoorTemperature";
        public const string ErrorCode = "midea.errorCode";
        public const string DisplayOn = "midea.displayOn";
        public const string FreezeProtection = "midea.freezeProtection";
        public const string Turbo = "midea.turbo";
    }
}
