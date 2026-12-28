using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Reeve.Plugins.DLNA.Tests;

internal sealed partial class MockUpnpRenderer : IAsyncDisposable
{
    [GeneratedRegex(@"<DesiredVolume>(\d+)</DesiredVolume>")]
    private static partial Regex DesiredVolumePattern();

    private readonly HttpListener listener = new();
    private readonly CancellationTokenSource cts = new();
    private readonly Task loopTask;
    public ConcurrentBag<string> ReceivedActions { get; } = new();
    public int Volume { get; set; } = 30;
    public string TransportState { get; set; } = "PLAYING";
    public int VolumeMaxScpd { get; set; } = 100;
    public string? LastSetVolume { get; private set; }
    public string Udn { get; init; } = "uuid:mock-1";
    public int Port { get; }
    public string DescriptionUrl => $"http://127.0.0.1:{Port}/rootDesc.xml";

    public MockUpnpRenderer()
    {
        Port = GetFreePort();
        listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        listener.Start();
        loopTask = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        while (!cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await listener.GetContextAsync().WaitAsync(cts.Token); }
            catch { return; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    private void Handle(HttpListenerContext ctx)
    {
        var path = ctx.Request.Url!.AbsolutePath;
        string body;
        if (path.EndsWith("rootDesc.xml"))
        {
            body = DescriptionXml();
        }
        else if (path == "/RenderingControl/scpd.xml")
        {
            body = ScpdXml();
        }
        else
        {
            var action = ctx.Request.Headers["SOAPACTION"] ?? "";
            ReceivedActions.Add(action);
            if (action.Contains("SetVolume"))
            {
                using var reader = new System.IO.StreamReader(ctx.Request.InputStream, ctx.Request.ContentEncoding);
                var reqBody = reader.ReadToEnd();
                var match = DesiredVolumePattern().Match(reqBody);
                if (match.Success) LastSetVolume = match.Groups[1].Value;
                body = Soap("SetVolumeResponse", "urn:schemas-upnp-org:service:RenderingControl:1", "");
            }
            else
            {
                body = action.Contains("GetVolume")
                    ? Soap("GetVolumeResponse", "urn:schemas-upnp-org:service:RenderingControl:1", $"<CurrentVolume>{Volume}</CurrentVolume>")
                    : action.Contains("GetTransportInfo")
                        ? Soap("GetTransportInfoResponse", "urn:schemas-upnp-org:service:AVTransport:1", $"<CurrentTransportState>{TransportState}</CurrentTransportState>")
                        : Soap("ActionResponse", "urn:schemas-upnp-org:service:AVTransport:1", "");
            }
        }
        var bytes = Encoding.UTF8.GetBytes(body);
        ctx.Response.ContentType = "text/xml; charset=\"utf-8\"";
        ctx.Response.OutputStream.Write(bytes);
        ctx.Response.Close();
    }

    private static string Soap(string el, string st, string inner) =>
        $"<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><u:{el} xmlns:u=\"{st}\">{inner}</u:{el}></s:Body></s:Envelope>";

    private string DescriptionXml() => $"""
        <root xmlns="urn:schemas-upnp-org:device-1-0"><device>
          <deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>
          <friendlyName>Mock Renderer</friendlyName><UDN>{Udn}</UDN>
          <serviceList>
            <service><serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>
              <controlURL>/AVTransport/control</controlURL><eventSubURL>/AVTransport/event</eventSubURL></service>
            <service><serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType>
              <controlURL>/RenderingControl/control</controlURL><eventSubURL>/RenderingControl/event</eventSubURL>
              <SCPDURL>/RenderingControl/scpd.xml</SCPDURL></service>
          </serviceList>
        </device></root>
        """;

    private string ScpdXml() => $"""
        <scpd xmlns="urn:schemas-upnp-org:service-1-0">
          <serviceStateTable>
            <stateVariable><name>Volume</name><dataType>ui2</dataType>
              <allowedValueRange><minimum>0</minimum><maximum>{VolumeMaxScpd}</maximum><step>1</step></allowedValueRange>
            </stateVariable>
            <stateVariable><name>Mute</name><dataType>boolean</dataType></stateVariable>
          </serviceStateTable>
        </scpd>
        """;

    private static int GetFreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start(); var p = ((IPEndPoint)l.LocalEndpoint).Port; l.Stop(); return p;
    }

    public async ValueTask DisposeAsync()
    {
        await cts.CancelAsync();
        await Task.Run(listener.Close).WaitAsync(TimeSpan.FromSeconds(10));
        await loopTask.WaitAsync(TimeSpan.FromSeconds(10));
        cts.Dispose();
    }
}
