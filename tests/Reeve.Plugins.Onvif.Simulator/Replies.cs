using System.Globalization;
using System.Security;
using System.Text;

namespace Reeve.Plugins.Onvif.Simulator;

internal static class Replies
{
    private const string Generic = "http://www.onvif.org/ver10/tptz";

    public static string Envelope(string prefix, string body, string action = "") => $"""
        <?xml version="1.0" encoding="UTF-8"?>
        <{prefix}:Envelope xmlns:{prefix}="http://www.w3.org/2003/05/soap-envelope"
          xmlns:tt="http://www.onvif.org/ver10/schema" xmlns:tds="http://www.onvif.org/ver10/device/wsdl"
          xmlns:trt="http://www.onvif.org/ver10/media/wsdl" xmlns:tr2="http://www.onvif.org/ver20/media/wsdl"
          xmlns:tptz="http://www.onvif.org/ver20/ptz/wsdl" xmlns:tev="http://www.onvif.org/ver10/events/wsdl"
          xmlns:wsnt="http://docs.oasis-open.org/wsn/b-2" xmlns:wsa5="http://www.w3.org/2005/08/addressing"
          xmlns:wstop="http://docs.oasis-open.org/wsn/t-1" xmlns:ter="http://www.onvif.org/ver10/error"
          xmlns:acme="http://acme.example/events">
        <{prefix}:Header>{(action.Length > 0 ? $"<wsa5:Action>{action}</wsa5:Action>" : "")}</{prefix}:Header>
        <{prefix}:Body>{body}</{prefix}:Body></{prefix}:Envelope>
        """;

    public static string Fault(string prefix, string subcode, string reason) => Envelope(prefix, $"""
        <{prefix}:Fault><{prefix}:Code><{prefix}:Value>{prefix}:Sender</{prefix}:Value>
        <{prefix}:Subcode><{prefix}:Value>{subcode}</{prefix}:Value></{prefix}:Subcode></{prefix}:Code>
        <{prefix}:Reason><{prefix}:Text xml:lang="en">{reason}</{prefix}:Text></{prefix}:Reason></{prefix}:Fault>
        """);

    public static string Clock(DateTimeOffset now) => string.Create(CultureInfo.InvariantCulture, $"""
        <tds:GetSystemDateAndTimeResponse><tds:SystemDateAndTime><tt:DateTimeType>NTP</tt:DateTimeType>
        <tt:DaylightSavings>false</tt:DaylightSavings><tt:TimeZone><tt:TZ>UTC0</tt:TZ></tt:TimeZone>
        <tt:UTCDateTime><tt:Time><tt:Hour>{now.Hour}</tt:Hour><tt:Minute>{now.Minute}</tt:Minute><tt:Second>{now.Second}</tt:Second></tt:Time>
        <tt:Date><tt:Year>{now.Year}</tt:Year><tt:Month>{now.Month}</tt:Month><tt:Day>{now.Day}</tt:Day></tt:Date></tt:UTCDateTime>
        </tds:SystemDateAndTime></tds:GetSystemDateAndTimeResponse>
        """);

    public static string Services(CameraModel camera, string root)
    {
        var services = new StringBuilder();
        void Add(string name, string path) => services.Append(CultureInfo.InvariantCulture,
            $"<tds:Service><tds:Namespace>{name}</tds:Namespace><tds:XAddr>{root}{path}</tds:XAddr><tds:Version><tt:Major>2</tt:Major><tt:Minor>60</tt:Minor></tds:Version></tds:Service>");
        Add("http://www.onvif.org/ver10/device/wsdl", "/onvif/device_service");
        if (camera.HasMedia)
        {
            Add("http://www.onvif.org/ver10/media/wsdl", "/onvif/media_service");
        }

        if (camera.HasMedia2)
        {
            Add("http://www.onvif.org/ver20/media/wsdl", "/onvif/media2_service");
        }

        if (camera.HasPtz)
        {
            Add("http://www.onvif.org/ver20/ptz/wsdl", "/onvif/ptz_service");
        }

        if (camera.HasEvents)
        {
            Add("http://www.onvif.org/ver10/events/wsdl", "/onvif/event_service");
        }

        return $"<tds:GetServicesResponse>{services}</tds:GetServicesResponse>";
    }

    public static string Capabilities(CameraModel camera, string root) => $"""
        <tds:GetCapabilitiesResponse><tds:Capabilities>
        <tt:Device><tt:XAddr>{root}/onvif/device_service</tt:XAddr></tt:Device>
        {(camera.HasEvents ? $"<tt:Events><tt:XAddr>{root}/onvif/event_service</tt:XAddr><tt:WSSubscriptionPolicySupport>true</tt:WSSubscriptionPolicySupport><tt:WSPullPointSupport>true</tt:WSPullPointSupport><tt:WSPausableSubscriptionManagerInterfaceSupport>false</tt:WSPausableSubscriptionManagerInterfaceSupport></tt:Events>" : "")}
        {(camera.HasMedia ? $"<tt:Media><tt:XAddr>{root}/onvif/media_service</tt:XAddr><tt:StreamingCapabilities><tt:RTPMulticast>false</tt:RTPMulticast><tt:RTP_TCP>true</tt:RTP_TCP><tt:RTP_RTSP_TCP>true</tt:RTP_RTSP_TCP></tt:StreamingCapabilities></tt:Media>" : "")}
        {(camera.HasPtz ? $"<tt:PTZ><tt:XAddr>{root}/onvif/ptz_service</tt:XAddr></tt:PTZ>" : "")}
        </tds:Capabilities></tds:GetCapabilitiesResponse>
        """;

    public static string Information(CameraModel camera) =>
        $"<tds:GetDeviceInformationResponse><tds:Manufacturer>{camera.Manufacturer}</tds:Manufacturer><tds:Model>{camera.Model}</tds:Model>"
      + $"<tds:FirmwareVersion>1.2.3</tds:FirmwareVersion><tds:SerialNumber>{camera.SerialNumber}</tds:SerialNumber><tds:HardwareId>1</tds:HardwareId></tds:GetDeviceInformationResponse>";

    public static string NetworkInterfaces() =>
        "<tds:GetNetworkInterfacesResponse><tds:NetworkInterfaces token=\"eth0\"><tt:Enabled>true</tt:Enabled><tt:Info><tt:Name>eth0</tt:Name>"
      + "<tt:HwAddress>02:00:00:00:00:01</tt:HwAddress><tt:MTU>1500</tt:MTU></tt:Info></tds:NetworkInterfaces></tds:GetNetworkInterfacesResponse>";

    private static string VideoSource(SimulatedProfile p) =>
        $"<tt:Name>source</tt:Name><tt:UseCount>2</tt:UseCount><tt:SourceToken>{p.Source}</tt:SourceToken><tt:Bounds x=\"0\" y=\"0\" width=\"2560\" height=\"1440\"/>";

    private static string Ptz() => $"""
        <tt:Name>ptz</tt:Name><tt:UseCount>2</tt:UseCount><tt:NodeToken>node_0</tt:NodeToken>
        <tt:DefaultAbsolutePantTiltPositionSpace>{Generic}/PanTiltSpaces/PositionGenericSpace</tt:DefaultAbsolutePantTiltPositionSpace>
        <tt:DefaultAbsoluteZoomPositionSpace>{Generic}/ZoomSpaces/PositionGenericSpace</tt:DefaultAbsoluteZoomPositionSpace>
        """;

    private const string Multicast =
        "<tt:Multicast><tt:Address><tt:Type>IPv4</tt:Type><tt:IPv4Address>0.0.0.0</tt:IPv4Address></tt:Address><tt:Port>0</tt:Port><tt:TTL>1</tt:TTL><tt:AutoStart>false</tt:AutoStart></tt:Multicast>";

    public static string MediaProfiles(CameraModel camera) => "<trt:GetProfilesResponse>" + string.Concat(camera.Profiles.Select(p => $"""
        <trt:Profiles fixed="true" token="{p.Token}"><tt:Name>{p.Name}</tt:Name>
        <tt:VideoSourceConfiguration token="vsc_{p.Source}">{VideoSource(p)}</tt:VideoSourceConfiguration>
        <tt:VideoEncoderConfiguration token="vec_{p.Token}"><tt:Name>encoder</tt:Name><tt:UseCount>1</tt:UseCount><tt:Encoding>{p.Encoding}</tt:Encoding>
        <tt:Resolution><tt:Width>{p.Width}</tt:Width><tt:Height>{p.Height}</tt:Height></tt:Resolution><tt:Quality>4</tt:Quality>
        {Multicast}<tt:SessionTimeout>PT60S</tt:SessionTimeout></tt:VideoEncoderConfiguration>
        {(p.Ptz && camera.HasPtz ? $"<tt:PTZConfiguration token=\"ptzc\">{Ptz()}</tt:PTZConfiguration>" : "")}</trt:Profiles>
        """)) + "</trt:GetProfilesResponse>";

    public static string Media2Profiles(CameraModel camera) => "<tr2:GetProfilesResponse>" + string.Concat(camera.Profiles.Select(p => $"""
        <tr2:Profiles token="{p.Token}" fixed="true"><tr2:Name>{p.Name}</tr2:Name><tr2:Configurations>
        <tr2:VideoSource token="vsc_{p.Source}">{VideoSource(p)}</tr2:VideoSource>
        <tr2:VideoEncoder token="vec_{p.Token}"><tt:Name>encoder</tt:Name><tt:UseCount>1</tt:UseCount><tt:Encoding>{p.Encoding}</tt:Encoding>
        <tt:Resolution><tt:Width>{p.Width}</tt:Width><tt:Height>{p.Height}</tt:Height></tt:Resolution><tt:Quality>4</tt:Quality></tr2:VideoEncoder>
        {(p.Ptz && camera.HasPtz ? $"<tr2:PTZ token=\"ptzc\">{Ptz()}</tr2:PTZ>" : "")}</tr2:Configurations></tr2:Profiles>
        """)) + "</tr2:GetProfilesResponse>";

    public static string MediaUri(string operation, string uri) =>
        $"<trt:{operation}Response><trt:MediaUri><tt:Uri>{SecurityElement.Escape(uri)}</tt:Uri><tt:InvalidAfterConnect>false</tt:InvalidAfterConnect>"
      + $"<tt:InvalidAfterReboot>false</tt:InvalidAfterReboot><tt:Timeout>PT0S</tt:Timeout></trt:MediaUri></trt:{operation}Response>";

    public static string Media2Uri(string operation, string uri) =>
        $"<tr2:{operation}Response><tr2:Uri>{SecurityElement.Escape(uri)}</tr2:Uri></tr2:{operation}Response>";

    public static string Node(CameraModel camera, string operation)
    {
        var absolute = camera.HasAbsolutePosition
            ? $"<tt:AbsolutePanTiltPositionSpace><tt:URI>{Generic}/PanTiltSpaces/PositionGenericSpace</tt:URI>{Range("X", -1, 1)}{Range("Y", -1, 1)}</tt:AbsolutePanTiltPositionSpace>"
              + $"<tt:AbsoluteZoomPositionSpace><tt:URI>{Generic}/ZoomSpaces/PositionGenericSpace</tt:URI>{Range("X", 0, 1)}</tt:AbsoluteZoomPositionSpace>"
            : "";
        return $"<tptz:{operation}Response><tptz:PTZNode token=\"node_0\" FixedHomePosition=\"false\"><tt:Name>node</tt:Name><tt:SupportedPTZSpaces>{absolute}"
             + $"<tt:ContinuousPanTiltVelocitySpace><tt:URI>{Generic}/PanTiltSpaces/VelocityGenericSpace</tt:URI>{Range("X", -1, 1)}{Range("Y", -1, 1)}</tt:ContinuousPanTiltVelocitySpace>"
             + $"</tt:SupportedPTZSpaces><tt:MaximumNumberOfPresets>16</tt:MaximumNumberOfPresets><tt:HomeSupported>true</tt:HomeSupported></tptz:PTZNode></tptz:{operation}Response>";
    }

    private static string Range(string axis, int min, int max) => $"<tt:{axis}Range><tt:Min>{min}</tt:Min><tt:Max>{max}</tt:Max></tt:{axis}Range>";

    public static string Presets(CameraModel camera) => "<tptz:GetPresetsResponse>"
        + string.Concat(camera.Presets.Select(p => $"<tptz:Preset token=\"{p.Token}\"><tt:Name>{p.Name}</tt:Name></tptz:Preset>"))
        + "</tptz:GetPresetsResponse>";

    public static string Status(CameraModel camera, bool moving, DateTimeOffset now) => string.Create(CultureInfo.InvariantCulture, $"""
        <tptz:GetStatusResponse><tptz:PTZStatus>{(camera.HasAbsolutePosition ? $"<tt:Position><tt:PanTilt x=\"{camera.Pan}\" y=\"{camera.Tilt}\" space=\"{Generic}/PanTiltSpaces/PositionGenericSpace\"/><tt:Zoom x=\"{camera.Zoom}\"/></tt:Position>" : "")}
        {(camera.ReportsMovement ? $"<tt:MoveStatus><tt:PanTilt>{(moving ? "MOVING" : "IDLE")}</tt:PanTilt><tt:Zoom>IDLE</tt:Zoom></tt:MoveStatus>" : "")}
        <tt:UtcTime>{Time(now)}</tt:UtcTime></tptz:PTZStatus></tptz:GetStatusResponse>
        """);

    public static string Relays(CameraModel camera) => "<tds:GetRelayOutputsResponse>" + string.Concat(camera.Relays.Select(r =>
        $"<tds:RelayOutputs token=\"{r.Token}\"><tt:Properties><tt:Mode>{(r.Monostable ? "Monostable" : "Bistable")}</tt:Mode><tt:DelayTime>{r.Delay}</tt:DelayTime>"
      + "<tt:IdleState>open</tt:IdleState></tt:Properties></tds:RelayOutputs>")) + "</tds:GetRelayOutputsResponse>";

    public static string Topics(CameraModel camera)
    {
        var set = string.Concat(camera.Topics.Select(topic =>
        {
            var segments = topic.Split('/');
            var open = string.Concat(segments.Select((s, i) =>
                i == 0 ? $"<{camera.TopicPrefix}:{s}>" : i == segments.Length - 1 ? $"<{s} wstop:topic=\"true\">" : $"<{s}>"));
            var close = string.Concat(segments.Reverse().Select((s, i) => i == segments.Length - 1 ? $"</{camera.TopicPrefix}:{s}>" : $"</{s}>"));
            return $"{open}<tt:MessageDescription IsProperty=\"true\"><tt:Source><tt:SimpleItemDescription Name=\"Source\" Type=\"tt:ReferenceToken\"/></tt:Source>"
                 + $"<tt:Data><tt:SimpleItemDescription Name=\"State\" Type=\"xs:boolean\"/></tt:Data></tt:MessageDescription>{close}";
        }));
        return "<tev:GetEventPropertiesResponse><tev:TopicNamespaceLocation>http://www.onvif.org/onvif/ver10/topics/topicns.xml</tev:TopicNamespaceLocation>"
             + $"<wsnt:FixedTopicSet>true</wsnt:FixedTopicSet><wstop:TopicSet xmlns:{camera.TopicPrefix}=\"http://www.onvif.org/ver10/topics\" xmlns:xs=\"http://www.w3.org/2001/XMLSchema\">{set}</wstop:TopicSet>"
             + "<wsnt:TopicExpressionDialect>http://www.onvif.org/ver10/tev/topicExpression/ConcreteSet</wsnt:TopicExpressionDialect>"
             + "<tev:MessageContentFilterDialect>http://www.onvif.org/ver10/tev/messageContentFilter/ItemFilter</tev:MessageContentFilterDialect>"
             + "<tev:MessageContentSchemaLocation>http://www.onvif.org/onvif/ver10/schema/onvif.xsd</tev:MessageContentSchemaLocation></tev:GetEventPropertiesResponse>";
    }

    public static string Notification(CameraModel camera, SimulatedState state, string operation, DateTimeOffset now) =>
        "<wsnt:NotificationMessage><wsnt:Topic Dialect=\"http://www.onvif.org/ver10/tev/topicExpression/ConcreteSet\" "
      + $"xmlns:{camera.TopicPrefix}=\"http://www.onvif.org/ver10/topics\">{camera.TopicPrefix}:{state.Topic}</wsnt:Topic>"
      + $"<wsnt:Message><tt:Message UtcTime=\"{Time(now)}\"{(operation.Length > 0 ? $" PropertyOperation=\"{operation}\"" : "")}>"
      + $"<tt:Source>{state.Source}</tt:Source><tt:Data>{state.Data}</tt:Data></tt:Message></wsnt:Message></wsnt:NotificationMessage>";

    public static string Time(DateTimeOffset moment) => moment.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}
