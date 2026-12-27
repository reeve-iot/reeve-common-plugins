using System.Net;
using Reeve.Plugins.TpLink.Simulator;

if (args.Length == 0)
{
    Console.WriteLine($"Usage: <kind>@<IPv4 address> ... [--quiet]\nKinds: {string.Join(", ", Showcase.Kinds)}");
    return 1;
}

var devices = new List<SimulatedDevice>();
foreach (var argument in args.Where(argument => !argument.StartsWith("--", StringComparison.Ordinal)))
{
    var (kind, address) = argument.Split('@') is [var first, var second]
        ? (first, IPAddress.Parse(second))
        : throw new ArgumentException($"'{argument}' is not <kind>@<IPv4 address>.");
    var device = Showcase.Create(kind, address, Ports.Standard, address.GetAddressBytes()[3]);
    device.Log.Echo = args.Contains("--quiet") ? null : entry => Console.WriteLine($"{kind} {entry}");
    devices.Add(device);
    Console.WriteLine($"{kind} at {address}, account {device.Account.Email} / {device.Account.Password}");
}

var stop = new TaskCompletionSource();
Console.CancelKeyPress += (_, pressed) =>
{
    pressed.Cancel = true;
    stop.TrySetResult();
};
await stop.Task;
foreach (var device in devices)
{
    await device.DisposeAsync();
}

return 0;
