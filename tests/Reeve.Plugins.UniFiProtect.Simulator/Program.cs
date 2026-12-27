using Reeve.Plugins.UniFiProtect.Simulator;

var port = args.Length > 0 ? int.Parse(args[0]) : 7443;
var apiKey = args.Length > 1 ? args[1] : "simulator-key";
await using var simulator = await ProtectSimulator.StartAsync(port, apiKey);
Console.WriteLine($"UniFi Protect simulator at {simulator.BaseUrl}");
Console.WriteLine($"API key: {simulator.ApiKey}");
Console.WriteLine($"Certificate SHA-256: {simulator.CertificateSha256}");
await simulator.WaitForShutdownAsync();
