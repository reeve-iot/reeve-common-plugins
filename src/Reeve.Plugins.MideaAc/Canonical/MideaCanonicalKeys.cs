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

    public static class StateKeys
    {
        public const string Mode = "mode";
        public const string TargetTemperature = "target_temperature";
        public const string CurrentTemperature = "current_temperature";
        public const string FanMode = "fan_mode";
        public const string SwingMode = "swing_mode";
        public const string SwingHorizontalMode = "swing_horizontal_mode";
        public const string Preset = "preset";
    }
}
