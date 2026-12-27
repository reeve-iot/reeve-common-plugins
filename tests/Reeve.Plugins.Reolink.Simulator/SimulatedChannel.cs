namespace Reeve.Plugins.Reolink.Simulator;

public sealed class SimulatedChannel
{
    public required int Index { get; init; }
    public required string Name { get; set; }
    public required string Model { get; init; }
    public bool Online { get; set; } = true;

    public bool HasInfraredLights { get; init; }
    public bool HasFloodlight { get; init; }
    public bool HasStatusLed { get; init; }
    public bool HasSiren { get; init; }
    public bool HasBattery { get; init; }
    public string FloodlightAbility { get; init; } = "floodLight";
    public string StatusLedAbility { get; init; } = "powerLed";
    public bool ReportsAiAsNumbers { get; init; }
    public bool HasDayNight { get; init; } = true;
    public bool AnswersGetEvents { get; init; } = true;
    public bool IsDoorbell { get; init; }
    public (int Min, int Max)? ZoomRange { get; init; }
    public int PtzType { get; init; }
    public IReadOnlyList<string> AiClasses { get; init; } = [];
    public List<SimulatedPreset> Presets { get; init; } = [];

    public bool Motion { get; set; }
    public HashSet<string> ActiveAi { get; } = [];
    public bool VisitorPressed { get; set; }

    public string DayNight { get; set; } = "Auto";
    public string AntiFlicker { get; set; } = "Outdoor";
    public string InfraredState { get; set; } = "Auto";
    public int FloodlightState { get; set; }
    public int FloodlightBrightness { get; set; } = 85;
    public string StatusLed { get; set; } = "On";
    public int ZoomPosition { get; set; }
    public bool SirenSounding { get; set; }
    public int? LastPresetId { get; set; }
}

public sealed record SimulatedPreset(int Id, string Name, bool Enabled = true);
