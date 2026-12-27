namespace Reeve.Plugins.Meross.Protocol;

internal static class MerossNamespaces
{
    public const string SystemAll = "Appliance.System.All";
    public const string SystemAbility = "Appliance.System.Ability";
    public const string EncryptEcdhe = "Appliance.Encrypt.ECDHE";
    public const string Toggle = "Appliance.Control.Toggle";
    public const string ToggleX = "Appliance.Control.ToggleX";
    public const string Light = "Appliance.Control.Light";
    public const string Electricity = "Appliance.Control.Electricity";
    public const string ConsumptionX = "Appliance.Control.ConsumptionX";
    public const string GarageDoorState = "Appliance.GarageDoor.State";
    public const string RollerShutterState = "Appliance.RollerShutter.State";
    public const string RollerShutterPosition = "Appliance.RollerShutter.Position";
    public const string ThermostatMode = "Appliance.Control.Thermostat.Mode";
    public const string HubBattery = "Appliance.Hub.Battery";
    public const string HubToggleX = "Appliance.Hub.ToggleX";
    public const string HubSensorAll = "Appliance.Hub.Sensor.All";
    public const string HubMts100All = "Appliance.Hub.Mts100.All";
    public const string HubMts100Mode = "Appliance.Hub.Mts100.Mode";
    public const string HubMts100Temperature = "Appliance.Hub.Mts100.Temperature";
}

internal static class MerossMethods
{
    public const string Get = "GET";
    public const string Set = "SET";
    public const string GetAck = "GETACK";
    public const string SetAck = "SETACK";
    public const string Error = "ERROR";
}
