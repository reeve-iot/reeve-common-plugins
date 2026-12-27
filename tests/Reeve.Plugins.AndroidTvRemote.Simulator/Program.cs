using System.Globalization;
using Reeve.Plugins.AndroidTvRemote.Simulator;

var ports = args.Select(arg => int.Parse(arg, CultureInfo.InvariantCulture)).ToArray();
await using var tv = new SimulatedTv(new SimulatedTvOptions
{
    RemotePort = ports.ElementAtOrDefault(0) is > 0 and var remote ? remote : 6466,
    PairingPort = ports.ElementAtOrDefault(1) is > 0 and var pairing ? pairing : 6467,
    PingInterval = TimeSpan.FromSeconds(5),
})
{
    Log = Console.WriteLine,
};
Console.WriteLine($"ready: {tv.RemotePort} {tv.PairingPort}");

while (await Console.In.ReadLineAsync() is { } line)
{
    var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
    switch (words)
    {
        case ["on"]: await tv.SwitchAsync(true); break;
        case ["off"]: await tv.SwitchAsync(false); break;
        case ["volume", var level]: await tv.SetVolumeAsync(int.Parse(level, CultureInfo.InvariantCulture), tv.IsMuted); break;
        case ["mute"]: await tv.SetVolumeAsync(tv.Level, true); break;
        case ["unmute"]: await tv.SetVolumeAsync(tv.Level, false); break;
        case ["app", var app]: await tv.OpenAppAsync(app); break;
        case ["forget"]: tv.ForgetClients(); break;
        case ["away"]: tv.GoAway(); break;
        case ["back"]: tv.Start(); break;
        case ["damaged"]: await tv.SendRawAsync([3, 0xFF, 0xFF, 0xFF]); break;
        case ["show"]: break;
        case ["quit"]: return;
        default: Console.WriteLine("on, off, volume <level>, mute, unmute, app <id>, forget, away, back, damaged, show, quit"); continue;
    }

    Console.WriteLine($"tv: on={tv.IsOn} volume={tv.Level}/{tv.MaxLevel} muted={tv.IsMuted} app={tv.App} remotes={tv.OpenRemotes}");
}
