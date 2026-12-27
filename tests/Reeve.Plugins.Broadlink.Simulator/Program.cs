using System.Globalization;
using System.Net;
using Reeve.Plugins.Broadlink.Simulator;

if (args.Length < 2 || !int.TryParse(args[0], NumberStyles.None, CultureInfo.InvariantCulture, out var port))
{
    await Console.Error.WriteLineAsync("Usage: <port> <kind>@<ipv4> [<kind>@<ipv4> ...] [--auto-learn]");
    await Console.Error.WriteLineAsync("Kinds: " + string.Join(", ", Showcase.Kinds));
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

var log = new EventLog();
using var done = new ManualResetEventSlim();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    done.Set();
};
AppDomain.CurrentDomain.ProcessExit += (_, _) => done.Set();

while (!done.Wait(200))
{
    log.WriteNew(devices);
}

foreach (var (_, device) in devices)
{
    await device.DisposeAsync();
}

return 0;
