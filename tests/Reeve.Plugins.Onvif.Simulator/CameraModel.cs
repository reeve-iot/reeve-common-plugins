namespace Reeve.Plugins.Onvif.Simulator;

public enum SignInMode
{
    MessageDigest,
    HttpDigest,
    HttpBasicOnly,
}

public enum Misbehaviour
{
    Refuse,
    RefuseAccess,
    Garbage,
    DocumentType,
    Endless,
    Bottomless,
    NoAnswer,
    HangUp,
    ServerError,
    BareRefusal,
}

public sealed record SimulatedProfile(
    string Token, string Name, string Encoding, int Width, int Height, string Source = "vs0", bool Ptz = true);

public sealed record SimulatedRelay(string Token, bool Monostable, string Delay);

public sealed record SimulatedState(string Topic, string Source, string Data);

public sealed class CameraModel
{
    public string? Username { get; set; } = "operator";

    public string? Password { get; set; } = "c0rrect horse";

    public SignInMode SignIn { get; set; } = SignInMode.MessageDigest;

    public string DigestAlgorithm { get; set; } = "MD5";

    public TimeSpan ClockOffset { get; set; }

    public string Manufacturer { get; set; } = "Acme";

    public string Model { get; set; } = "Dome 4";

    public string SerialNumber { get; set; } = "SN-0001";

    public bool ListsServices { get; set; } = true;

    public bool HasMedia { get; set; } = true;

    public bool HasMedia2 { get; set; } = true;

    public bool HasPtz { get; set; } = true;

    public bool HasAbsolutePosition { get; set; } = true;

    public bool ReportsMovement { get; set; } = true;

    public bool HasEvents { get; set; } = true;

    public int MostSubscriptions { get; set; } = 32;

    public bool RepeatsStates { get; set; } = true;

    public string RepeatOperation { get; set; } = "Initialized";

    public bool ListsTopics { get; set; } = true;

    public bool AnswersPullsAtOnce { get; set; }

    public bool ExtendsOnPull { get; set; }

    public bool UsesReferenceParameters { get; set; }

    public TimeSpan LongestSubscription { get; set; } = TimeSpan.FromHours(1);

    public string TopicPrefix { get; set; } = "tns1";

    public string EnvelopePrefix { get; set; } = "SOAP-ENV";

    public string? AdvertisedAuthority { get; set; }

    public string? SubscriptionAuthority { get; set; }

    public string? StreamAuthority { get; set; }

    public string StreamUserInfo { get; set; } = "";

    public bool SnapshotNeedsSignIn { get; set; }

    public List<SimulatedProfile> Profiles { get; } =
    [
        new("prof_sub", "SubStream", "H264", 640, 360),
        new("prof_main", "MainStream", "H264", 2560, 1440),
    ];

    public List<(string Token, string Name)> Presets { get; } = [("1", "Gate"), ("2", "Garden")];

    public List<SimulatedRelay> Relays { get; } = [new("relay_0", false, "PT0S")];

    public Dictionary<string, SimulatedState> States { get; } = new(StringComparer.Ordinal)
    {
        ["motion"] = new("RuleEngine/CellMotionDetector/Motion",
            Item("VideoSourceConfigurationToken", "vsc_vs0") + Item("VideoAnalyticsConfigurationToken", "va0") + Item("Rule", "MyMotionDetectorRule"),
            Item("IsMotion", "false")),
        ["input"] = new("Device/Trigger/DigitalInput", Item("InputToken", "di_0"), Item("LogicalState", "false")),
        ["tamper"] = new("RuleEngine/TamperDetector/Tamper",
            Item("VideoSourceConfigurationToken", "vsc_vs0") + Item("VideoAnalyticsConfigurationToken", "va0") + Item("Rule", "MyTamperDetectorRule"),
            Item("IsTamper", "false")),
    };

    public List<string> Topics { get; } =
    [
        "RuleEngine/CellMotionDetector/Motion", "RuleEngine/TamperDetector/Tamper", "RuleEngine/MyRuleDetector/PeopleDetect",
        "RuleEngine/LineDetector/Crossed", "Device/Trigger/DigitalInput", "Device/Trigger/Relay",
    ];

    public Dictionary<string, Misbehaviour> Misbehaviours { get; } = new(StringComparer.Ordinal);

    public double Pan { get; set; } = 0.25;

    public double Tilt { get; set; } = -0.5;

    public double Zoom { get; set; } = 0.5;

    public int PollsWhileMoving { get; set; }

    public Dictionary<string, bool> RelayStates { get; } = new(StringComparer.Ordinal);

    public int Restarts { get; set; }

    public static string Item(string name, string value) => $"<tt:SimpleItem Name=\"{name}\" Value=\"{value}\"/>";
}
