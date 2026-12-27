using Reeve.Plugins.Reolink.Simulator;

var profile = Option("--profile") ?? "camera";
var port = int.Parse(Option("--port") ?? "8580");
var bind = Option("--bind") ?? "127.0.0.1";

await using var simulator = await ReolinkSimulator.StartAsync(SimulatedDevice.Create(profile), port, bind);
Console.WriteLine($"Simulated Reolink {simulator.Device.Model} ({profile}) at {simulator.BaseAddress}, "
                + $"user {simulator.Device.Username}, password {simulator.Device.Password}");

await simulator.WaitForShutdownAsync();

string? Option(string name)
{
    var at = Array.IndexOf(args, name);
    return at >= 0 && at + 1 < args.Length ? args[at + 1] : null;
}
