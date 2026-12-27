using System.Globalization;
using System.Text.Json.Nodes;
using Reeve.Plugins.Onvif.Simulator;

var port = Array.IndexOf(args, "--port") is >= 0 and var at && at + 1 < args.Length
    ? int.Parse(args[at + 1], CultureInfo.InvariantCulture)
    : 8580;
var camera = new CameraModel();
if (args.Contains("--without-events"))
{
    camera.HasEvents = false;
}

await using var simulator = await OnvifSimulator.StartAsync(camera, port);
Console.WriteLine($"ONVIF simulator on {simulator.Address}, account {camera.Username} / {camera.Password}");
Console.WriteLine("Each line on standard input reports a state: <key> <topic> <source name=value> <data name=value>");
simulator.CallReceived += call => Console.WriteLine(new JsonObject { ["operation"] = call.Operation, ["path"] = call.Path, ["body"] = call.Body }.ToJsonString());
_ = Task.Run(ReportStatesAsync);
await simulator.UntilStoppedAsync();

async Task ReportStatesAsync()
{
    while (await Console.In.ReadLineAsync() is { } line)
    {
        var words = line.Split(' ');
        if (words.Length == 4)
        {
            simulator.Report(words[0], new SimulatedState(words[1], Item(words[2]), Item(words[3])));
        }
    }
}

static string Item(string pair) => CameraModel.Item(pair.Split('=')[0], pair.Split('=')[1]);
