using System.Globalization;
using System.Net;
using Reeve.Plugins.Broadlink.Simulator;

if (args.Length < 2 || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var port))
{
    Console.Error.WriteLine("Usage: <port> <kind>@<ipv4> [<kind>@<ipv4> ...] [--auto-learn]");
    Console.Error.WriteLine("Kinds: " + string.Join(", ", Showcase.Kinds));
    return 2;
}

var autoLearn = args.Contains("--auto-learn");
var devices = new List<(string Kind, SimulatedDevice Device)>();
foreach (var spec in args.Skip(1).Where(a => a != "--auto-learn"))
{
    var parts = spec.Split('@');
    var device = Showcase.Create(parts[0], IPAddress.Parse(parts[1]), port);
    if (autoLearn && device.Behaviour is RemoteBehaviour remote)
    {
        remote.HearsOnNextLearn = Showcase.LearnableCode();
        remote.HeldRadioMegahertz = 433.92;
    }

    devices.Add((parts[0], device));
    Console.WriteLine($"listening {parts[0]} {device.EndPoint}");
}

var reported = new Dictionary<string, int>();
using var done = new ManualResetEventSlim();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    done.Set();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => done.Set();

while (!done.Wait(200))
{
    foreach (var (kind, device) in devices)
    {
        switch (device.Behaviour)
        {
            case PlugBehaviour plug:
                Report(kind, plug.Switched.Count, i => $"switched {(plug.Switched[i] ? "on" : "off")}");
                break;
            case JsonPlugBehaviour json:
                Report(kind, json.Written.Count, i => $"wrote {json.Written[i]}");
                break;
            case StripBehaviour strip:
                Report(kind, strip.Switched.Count, i => $"switched mask {strip.Switched[i].Mask} {(strip.Switched[i].On ? "on" : "off")}");
                break;
            case RemoteBehaviour remote:
                Report(kind, remote.Transmitted.Count, i => $"transmitted {Convert.ToBase64String(remote.Transmitted[i])}");
                break;
        }
    }
}

foreach (var (_, device) in devices)
{
    await device.DisposeAsync();
}

return 0;

void Report(string kind, int count, Func<int, string> describe)
{
    var seen = reported.GetValueOrDefault(kind);
    for (var i = seen; i < count; i++)
    {
        Console.WriteLine($"event {kind} {describe(i)}");
    }

    reported[kind] = count;
}
