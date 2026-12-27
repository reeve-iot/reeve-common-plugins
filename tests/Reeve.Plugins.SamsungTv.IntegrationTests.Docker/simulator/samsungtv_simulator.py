import asyncio
import base64
import binascii
import json
import os
import ssl
import subprocess
import tempfile
import uuid
from html import escape
from typing import Any
from xml.etree import ElementTree

from aiohttp import ClientSession, ClientTimeout, WSMsgType, web

REMOTE_PATH = "/api/v2/channels/samsung.remote.control"
RENDERING_CONTROL = "urn:schemas-upnp-org:service:RenderingControl:1"
SERVICES = {
    "RenderingControl": RENDERING_CONTROL,
    "AVTransport": "urn:schemas-upnp-org:service:AVTransport:1",
    "ConnectionManager": "urn:schemas-upnp-org:service:ConnectionManager:1",
}

DEFAULTS: dict[str, Any] = {
    "name": "[TV] Living room",
    "model_name": "QE55Q80RATXXH",
    "device_id": "uuid:6a1c2f0e-5b1d-4c3a-9d2e-0123456789ab",
    "wifi_mac": "aa:bb:cc:dd:ee:01",
    "token_auth": True,
    "tls_remote": True,
    "remote_in_standby": False,
    "upnp_in_standby": False,
    "device_info_status": 200,
    "power_off_at_press": 0,
    "drop_at_press": 0,
    "reports_power_state": True,
    "frame": False,
    "power": "on",
    "pairing": "accept",
    "pairing_delay": 0.2,
    "pairing_timeout": 2.0,
    "tokens": [],
    "apps_supported": True,
    "apps": [
        {"appId": "3201907018807", "app_type": 2, "icon": "/opt/share/webappservice/apps_icon/netflix.png",
         "is_lock": 0, "name": "Netflix"},
        {"appId": "111299001912", "app_type": 2, "icon": "/opt/share/webappservice/apps_icon/youtube.png",
         "is_lock": 0, "name": "YouTube"},
        {"appId": "org.tizen.browser", "app_type": 4, "icon": "/opt/share/webappservice/apps_icon/browser.png",
         "is_lock": 0, "name": "Internet"},
    ],
    "volume": 10,
    "muted": False,
    "upnp": True,
}


class Television:
    def __init__(self) -> None:
        self.settings: dict[str, Any] = {}
        self.received: list[dict[str, Any]] = []
        self.keys: list[dict[str, str]] = []
        self.launched: list[dict[str, Any]] = []
        self.clients: dict[str, dict[str, Any]] = {}
        self.sockets: dict[str, web.WebSocketResponse] = {}
        self.subscriptions: dict[str, dict[str, Any]] = {}
        self.soap_actions: list[str] = []
        self.wake_packets: list[str] = []
        self.art_mode = False
        self.held_presses = 0
        self.token_counter = 0
        self.connections = 0
        self.plain_connections = 0
        self.changed = asyncio.Condition()
        self.reset()

    def reset(self) -> None:
        self.settings = json.loads(json.dumps(DEFAULTS))
        self.received.clear()
        self.keys.clear()
        self.launched.clear()
        self.soap_actions.clear()
        self.wake_packets.clear()
        self.subscriptions.clear()
        self.art_mode = False
        self.held_presses = 0
        self.connections = 0
        self.plain_connections = 0

    @property
    def is_on(self) -> bool:
        return self.settings["power"] == "on"

    async def notify(self) -> None:
        async with self.changed:
            self.changed.notify_all()

    async def state_when(self, name: str, count: int, seconds: float) -> dict[str, Any]:
        async with self.changed:
            try:
                await asyncio.wait_for(self.changed.wait_for(lambda: self.reached(name, count)), seconds)
            except TimeoutError:
                pass
        return self.state()

    def reached(self, name: str, count: int) -> bool:
        if name == "idle":
            return not self.clients
        return len(self.state()[name]) >= count

    def state(self) -> dict[str, Any]:
        return {
            "settings": self.settings,
            "received": self.received,
            "keys": self.keys,
            "launched": self.launched,
            "clients": list(self.clients.values()),
            "subscriptions": len(self.subscriptions),
            "soapActions": self.soap_actions,
            "wakePackets": self.wake_packets,
            "artMode": self.art_mode,
            "connections": self.connections,
            "plainConnections": self.plain_connections,
        }

    def device_info(self, request: web.Request) -> dict[str, Any]:
        settings = self.settings
        device: dict[str, Any] = {
            "FrameTVSupport": "true" if settings["frame"] else "false",
            "GamePadSupport": "true",
            "ImeSyncedSupport": "true",
            "OS": "Tizen",
            "TokenAuthSupport": "true" if settings["token_auth"] else "false",
            "VoiceSupport": "true",
            "countryCode": "PL",
            "description": "Samsung DTV RCR",
            "developerIP": "0.0.0.0",
            "developerMode": "0",
            "duid": settings["device_id"],
            "firmwareVersion": "Unknown",
            "id": settings["device_id"],
            "ip": request.host.split(":")[0],
            "model": "19_MUSEM_UHD",
            "modelName": settings["model_name"],
            "name": settings["name"],
            "networkType": "wireless",
            "resolution": "3840x2160",
            "smartHubAgreement": "true",
            "type": "Samsung SmartTV",
            "udn": settings["device_id"],
            "wifiMac": settings["wifi_mac"],
        }
        if settings["reports_power_state"]:
            device["PowerState"] = settings["power"]
        return {
            "device": device,
            "id": settings["device_id"],
            "isSupport": json.dumps({"DMP_DRM_PLAYREADY": "false", "remote_available": "true"}),
            "name": settings["name"],
            "remote": "1.0",
            "type": "Samsung SmartTV",
            "uri": f"{request.scheme}://{request.host}/api/v2/",
            "version": "2.0.25",
        }

    async def set_power(self, power: str) -> None:
        if self.settings["power"] == power:
            return
        self.settings["power"] = power
        if power != "on":
            await asyncio.sleep(0.05)
            for socket in list(self.sockets.values()):
                await socket.close()

    async def set_volume(self, volume: int | None = None, muted: bool | None = None) -> None:
        if volume is not None:
            self.settings["volume"] = max(0, min(100, volume))
        if muted is not None:
            self.settings["muted"] = muted
        await self.notify_subscribers()

    def last_change(self) -> str:
        event = (
            '<Event xmlns="urn:schemas-upnp-org:metadata-1-0/RCS/"><InstanceID val="0">'
            f'<Volume channel="Master" val="{self.settings["volume"]}"/>'
            f'<Mute channel="Master" val="{1 if self.settings["muted"] else 0}"/>'
            "</InstanceID></Event>"
        )
        return (
            '<?xml version="1.0"?><e:propertyset xmlns:e="urn:schemas-upnp-org:event-1-0">'
            f"<e:property><LastChange>{escape(event)}</LastChange></e:property></e:propertyset>"
        )

    async def notify_subscribers(self, only: str | None = None) -> None:
        body = self.last_change()
        async with ClientSession(timeout=ClientTimeout(total=3)) as session:
            for sid, subscription in list(self.subscriptions.items()):
                if subscription["service"] != "RenderingControl" or (only is not None and sid != only):
                    continue
                headers = {
                    "NT": "upnp:event",
                    "NTS": "upnp:propchange",
                    "SID": sid,
                    "SEQ": str(subscription["seq"]),
                    "Content-Type": 'text/xml; charset="utf-8"',
                }
                subscription["seq"] += 1
                try:
                    async with session.request("NOTIFY", subscription["callback"], data=body, headers=headers):
                        pass
                except Exception:  # noqa: BLE001
                    self.subscriptions.pop(sid, None)


TV = Television()


def _refuse_while_off(request: web.Request) -> bool:
    if TV.is_on or TV.settings["reports_power_state"]:
        return False
    if request.transport is not None:
        request.transport.close()
    return True


async def device_info(request: web.Request) -> web.StreamResponse:
    if _refuse_while_off(request):
        return web.Response(status=503)
    if TV.settings["device_info_status"] != 200:
        return web.Response(status=TV.settings["device_info_status"])
    return web.json_response(TV.device_info(request))


def _client_name(request: web.Request) -> str | None:
    encoded = request.query.get("name")
    if not encoded:
        return None
    try:
        return base64.b64decode(encoded, validate=True).decode("utf-8")
    except (binascii.Error, UnicodeDecodeError):
        return None


async def _admit(request: web.Request, socket: web.WebSocketResponse) -> str | None:
    settings = TV.settings
    if not settings["token_auth"]:
        return ""
    if request.scheme != "https":
        await socket.send_json({"event": "ms.channel.unauthorized"})
        return None
    token = request.query.get("token")
    if token and token in settings["tokens"]:
        return ""
    pairing = settings["pairing"]
    if pairing == "accept":
        await asyncio.sleep(settings["pairing_delay"])
        TV.token_counter += 1
        issued = f"{10000000 + TV.token_counter}"
        settings["tokens"].append(issued)
        return issued
    if pairing == "deny":
        await asyncio.sleep(settings["pairing_delay"])
        await socket.send_json({"event": "ms.channel.unauthorized"})
        return None
    await asyncio.sleep(settings["pairing_timeout"])
    await socket.send_json({"event": "ms.channel.timeOut"})
    return None


async def remote_channel(request: web.Request) -> web.StreamResponse:
    TV.connections += 1
    if request.scheme != "https":
        TV.plain_connections += 1
    if not (TV.is_on or TV.settings["remote_in_standby"]) or (request.scheme == "https" and not TV.settings["tls_remote"]):
        if request.transport is not None:
            request.transport.close()
        return web.Response(status=503)
    socket = web.WebSocketResponse()
    await socket.prepare(request)
    issued = await _admit(request, socket)
    if issued is None:
        await socket.close()
        return socket

    client_id = str(uuid.uuid4())
    name = _client_name(request)
    client = {
        "attributes": {"name": request.query.get("name")},
        "connectTime": 1700000000000,
        "deviceName": request.query.get("name"),
        "id": client_id,
        "isHost": False,
    }
    TV.clients[client_id] = {"id": client_id, "name": name, "tls": request.scheme == "https", "token": request.query.get("token")}
    TV.sockets[client_id] = socket
    data: dict[str, Any] = {"clients": [client], "id": client_id}
    if issued:
        data["token"] = issued
    await socket.send_json({"data": data, "event": "ms.channel.connect"})
    try:
        async for message in socket:
            if message.type != WSMsgType.TEXT:
                continue
            await _handle(socket, message.data)
            await TV.notify()
    finally:
        TV.clients.pop(client_id, None)
        TV.sockets.pop(client_id, None)
        await TV.notify()
    return socket


async def _handle(socket: web.WebSocketResponse, text: str) -> None:
    try:
        message = json.loads(text)
    except json.JSONDecodeError:
        await socket.send_json({"event": "ms.error", "data": {"message": "invalid message"}})
        return
    TV.received.append(message)
    method = message.get("method")
    params = message.get("params") or {}
    if method == "ms.remote.control":
        if params.get("TypeOfRemote") != "SendRemoteKey":
            return
        await _key(str(params.get("Cmd")), str(params.get("DataOfCmd")))
        return
    if method == "ms.channel.emit":
        event = params.get("event")
        if event == "ed.installedApp.get":
            if TV.settings["apps_supported"]:
                await socket.send_json(
                    {"data": {"data": TV.settings["apps"]}, "event": "ed.installedApp.get", "from": "host"}
                )
            return
        if event == "ed.apps.launch":
            TV.launched.append(params.get("data") or {})
            await socket.send_json({"data": True, "event": "ed.apps.launch", "from": "host"})
            return
        return
    await socket.send_json({"event": "ms.error", "data": {"message": f"unrecognized method value : {method}"}})


async def _key(command: str, key: str) -> None:
    TV.keys.append({"cmd": command, "key": key})
    if key == "KEY_POWER":
        await _power_key(command)
    elif command == "Click" and key == "KEY_VOLUP":
        await TV.set_volume(volume=TV.settings["volume"] + 1)
    elif command == "Click" and key == "KEY_VOLDOWN":
        await TV.set_volume(volume=TV.settings["volume"] - 1)
    elif command == "Click" and key == "KEY_MUTE":
        await TV.set_volume(muted=not TV.settings["muted"])


async def _power_key(command: str) -> None:
    if not TV.settings["frame"]:
        if command == "Click":
            await TV.set_power("standby")
        return
    if command == "Click":
        TV.art_mode = not TV.art_mode
    elif command == "Press":
        TV.held_presses += 1
        if TV.held_presses == TV.settings["power_off_at_press"]:
            await TV.set_power("standby")
        if TV.held_presses == TV.settings["drop_at_press"]:
            for socket in list(TV.sockets.values()):
                await socket.close()
    elif command == "Release":
        held, TV.held_presses = TV.held_presses, 0
        if held >= 30:
            await TV.set_power("standby")
        else:
            TV.art_mode = not TV.art_mode


def _upnp_available(request: web.Request) -> bool:
    if TV.settings["upnp"] and (TV.is_on or TV.settings["upnp_in_standby"]):
        return True
    if request.transport is not None:
        request.transport.close()
    return False


async def description(request: web.Request) -> web.StreamResponse:
    if not _upnp_available(request):
        return web.Response(status=503)
    services = "".join(
        f"<service><serviceType>{service_type}</serviceType>"
        f"<serviceId>urn:upnp-org:serviceId:{name}</serviceId>"
        f"<controlURL>/upnp/control/{name}1</controlURL>"
        f"<eventSubURL>/upnp/event/{name}1</eventSubURL>"
        f"<SCPDURL>/{name}_1.xml</SCPDURL></service>"
        for name, service_type in SERVICES.items()
    )
    body = (
        '<?xml version="1.0"?><root xmlns="urn:schemas-upnp-org:device-1-0"><specVersion><major>1</major>'
        "<minor>0</minor></specVersion><device>"
        "<deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>"
        f"<friendlyName>{escape(TV.settings['name'])}</friendlyName>"
        "<manufacturer>Samsung Electronics</manufacturer><modelName>"
        f"{escape(TV.settings['model_name'])}</modelName>"
        f"<UDN>{TV.settings['device_id']}</UDN><serviceList>{services}</serviceList></device></root>"
    )
    return web.Response(text=body, content_type="text/xml")


RENDERING_CONTROL_SCPD = """<?xml version="1.0"?>
<scpd xmlns="urn:schemas-upnp-org:service-1-0"><specVersion><major>1</major><minor>0</minor></specVersion>
<actionList>
<action><name>GetVolume</name><argumentList>
<argument><name>InstanceID</name><direction>in</direction><relatedStateVariable>A_ARG_TYPE_InstanceID</relatedStateVariable></argument>
<argument><name>Channel</name><direction>in</direction><relatedStateVariable>A_ARG_TYPE_Channel</relatedStateVariable></argument>
<argument><name>CurrentVolume</name><direction>out</direction><relatedStateVariable>Volume</relatedStateVariable></argument>
</argumentList></action>
<action><name>SetVolume</name><argumentList>
<argument><name>InstanceID</name><direction>in</direction><relatedStateVariable>A_ARG_TYPE_InstanceID</relatedStateVariable></argument>
<argument><name>Channel</name><direction>in</direction><relatedStateVariable>A_ARG_TYPE_Channel</relatedStateVariable></argument>
<argument><name>DesiredVolume</name><direction>in</direction><relatedStateVariable>Volume</relatedStateVariable></argument>
</argumentList></action>
<action><name>GetMute</name><argumentList>
<argument><name>InstanceID</name><direction>in</direction><relatedStateVariable>A_ARG_TYPE_InstanceID</relatedStateVariable></argument>
<argument><name>Channel</name><direction>in</direction><relatedStateVariable>A_ARG_TYPE_Channel</relatedStateVariable></argument>
<argument><name>CurrentMute</name><direction>out</direction><relatedStateVariable>Mute</relatedStateVariable></argument>
</argumentList></action>
<action><name>SetMute</name><argumentList>
<argument><name>InstanceID</name><direction>in</direction><relatedStateVariable>A_ARG_TYPE_InstanceID</relatedStateVariable></argument>
<argument><name>Channel</name><direction>in</direction><relatedStateVariable>A_ARG_TYPE_Channel</relatedStateVariable></argument>
<argument><name>DesiredMute</name><direction>in</direction><relatedStateVariable>Mute</relatedStateVariable></argument>
</argumentList></action>
</actionList>
<serviceStateTable>
<stateVariable sendEvents="yes"><name>LastChange</name><dataType>string</dataType></stateVariable>
<stateVariable sendEvents="no"><name>Volume</name><dataType>ui2</dataType>
<allowedValueRange><minimum>0</minimum><maximum>100</maximum><step>1</step></allowedValueRange></stateVariable>
<stateVariable sendEvents="no"><name>Mute</name><dataType>boolean</dataType></stateVariable>
<stateVariable sendEvents="no"><name>A_ARG_TYPE_InstanceID</name><dataType>ui4</dataType></stateVariable>
<stateVariable sendEvents="no"><name>A_ARG_TYPE_Channel</name><dataType>string</dataType>
<allowedValueList><allowedValue>Master</allowedValue></allowedValueList></stateVariable>
</serviceStateTable></scpd>"""

EMPTY_SCPD = """<?xml version="1.0"?>
<scpd xmlns="urn:schemas-upnp-org:service-1-0"><specVersion><major>1</major><minor>0</minor></specVersion>
<actionList></actionList><serviceStateTable>
<stateVariable sendEvents="yes"><name>LastChange</name><dataType>string</dataType></stateVariable>
</serviceStateTable></scpd>"""


async def scpd(request: web.Request) -> web.StreamResponse:
    if not _upnp_available(request):
        return web.Response(status=503)
    name = request.match_info["name"]
    return web.Response(text=RENDERING_CONTROL_SCPD if name == "RenderingControl" else EMPTY_SCPD, content_type="text/xml")


def _soap_fault(code: int, text: str) -> web.Response:
    body = (
        '<?xml version="1.0"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><s:Fault>'
        "<faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring><detail>"
        f'<UPnPError xmlns="urn:schemas-upnp-org:control-1-0"><errorCode>{code}</errorCode>'
        f"<errorDescription>{text}</errorDescription></UPnPError></detail></s:Fault></s:Body></s:Envelope>"
    )
    return web.Response(status=500, text=body, content_type="text/xml")


async def control(request: web.Request) -> web.StreamResponse:
    if not _upnp_available(request):
        return web.Response(status=503)
    if request.match_info["name"] != "RenderingControl":
        return _soap_fault(401, "Invalid Action")
    header = request.headers.get("SOAPACTION", "").strip('"')
    service_type, _, action = header.partition("#")
    if service_type != RENDERING_CONTROL:
        return _soap_fault(401, "Invalid Action")
    envelope = ElementTree.fromstring(await request.text())
    call = next((element for element in envelope.iter() if element.tag.endswith("}" + action)), None)
    if call is None:
        return _soap_fault(402, "Invalid Args")
    arguments = {child.tag: (child.text or "") for child in call}
    TV.soap_actions.append(action)
    if arguments.get("InstanceID") != "0" or arguments.get("Channel") != "Master":
        return _soap_fault(402, "Invalid Args")

    result = ""
    if action == "GetVolume":
        result = f"<CurrentVolume>{TV.settings['volume']}</CurrentVolume>"
    elif action == "GetMute":
        result = f"<CurrentMute>{1 if TV.settings['muted'] else 0}</CurrentMute>"
    elif action == "SetVolume":
        desired = arguments.get("DesiredVolume", "")
        if not desired.isdigit() or int(desired) > 100:
            return _soap_fault(601, "Argument Value Out of Range")
        await TV.set_volume(volume=int(desired))
    elif action == "SetMute":
        desired = arguments.get("DesiredMute", "")
        if desired not in ("0", "1", "true", "false"):
            return _soap_fault(402, "Invalid Args")
        await TV.set_volume(muted=desired in ("1", "true"))
    else:
        return _soap_fault(401, "Invalid Action")
    body = (
        '<?xml version="1.0" encoding="utf-8"?><s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/" '
        's:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body>'
        f'<u:{action}Response xmlns:u="{RENDERING_CONTROL}">{result}</u:{action}Response></s:Body></s:Envelope>'
    )
    return web.Response(text=body, content_type="text/xml")


async def events(request: web.Request) -> web.StreamResponse:
    if not _upnp_available(request):
        return web.Response(status=503)
    name = request.match_info["name"]
    sid = request.headers.get("SID")
    if request.method == "UNSUBSCRIBE":
        TV.subscriptions.pop(sid or "", None)
        return web.Response()
    if sid:
        if sid not in TV.subscriptions:
            return web.Response(status=412)
        return web.Response(headers={"SID": sid, "TIMEOUT": "Second-300"})
    callback = request.headers.get("CALLBACK", "").strip("<>")
    if not callback or request.headers.get("NT") != "upnp:event":
        return web.Response(status=412)
    sid = f"uuid:{uuid.uuid4()}"
    TV.subscriptions[sid] = {"service": name, "callback": callback, "seq": 0}
    if name == "RenderingControl":
        asyncio.get_running_loop().call_later(0.05, lambda: asyncio.ensure_future(TV.notify_subscribers(only=sid)))
    return web.Response(headers={"SID": sid, "TIMEOUT": "Second-300"})


async def test_state(request: web.Request) -> web.StreamResponse:
    name = request.query.get("wait")
    if name is None:
        return web.json_response(TV.state())
    if name not in ("keys", "launched", "wakePackets", "idle"):
        return web.json_response({"unknown": name}, status=400)
    return web.json_response(await TV.state_when(name, int(request.query.get("count", "1")), 10))


async def test_settings(request: web.Request) -> web.StreamResponse:
    changes = await request.json()
    unknown = [key for key in changes if key not in DEFAULTS]
    if unknown:
        return web.json_response({"unknown": unknown}, status=400)
    power = changes.pop("power", None)
    volume = changes.pop("volume", None)
    muted = changes.pop("muted", None)
    TV.settings.update(changes)
    if power is not None:
        await TV.set_power(power)
    if volume is not None or muted is not None:
        await TV.set_volume(volume=volume, muted=muted)
    return web.json_response(TV.state())


async def test_reset(_: web.Request) -> web.StreamResponse:
    for socket in list(TV.sockets.values()):
        await socket.close()
    TV.reset()
    return web.json_response(TV.state())


class WakeListener(asyncio.DatagramProtocol):
    def datagram_received(self, data: bytes, addr: tuple[str, int]) -> None:
        if len(data) == 102 and data[:6] == b"\xff" * 6 and data[6:] == data[6:12] * 16:
            TV.wake_packets.append(":".join(f"{byte:02x}" for byte in data[6:12]))
            asyncio.ensure_future(TV.notify())


def _certificate() -> ssl.SSLContext:
    directory = tempfile.mkdtemp()
    certificate, key = os.path.join(directory, "tv.crt"), os.path.join(directory, "tv.key")
    subprocess.run(
        ["openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "30", "-subj", "/CN=SmartViewSDK",
         "-keyout", key, "-out", certificate],
        check=True,
        capture_output=True,
    )
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER)
    context.load_cert_chain(certificate, key)
    return context


def _television() -> web.Application:
    application = web.Application()
    application.router.add_get("/api/v2/", device_info)
    application.router.add_get(REMOTE_PATH, remote_channel)
    return application


def _renderer() -> web.Application:
    application = web.Application()
    application.router.add_get("/dmr", description)
    application.router.add_get("/{name}_1.xml", scpd)
    application.router.add_post("/upnp/control/{name}1", control)
    application.router.add_route("SUBSCRIBE", "/upnp/event/{name}1", events)
    application.router.add_route("UNSUBSCRIBE", "/upnp/event/{name}1", events)
    return application


def _test_port() -> web.Application:
    application = web.Application()
    application.router.add_get("/state", test_state)
    application.router.add_post("/settings", test_settings)
    application.router.add_post("/reset", test_reset)
    return application


async def main() -> None:
    address = os.environ.get("SIMULATOR_BIND", "0.0.0.0")
    ports = {
        "plain": int(os.environ.get("SIMULATOR_PLAIN_PORT", "8001")),
        "tls": int(os.environ.get("SIMULATOR_TLS_PORT", "8002")),
        "upnp": int(os.environ.get("SIMULATOR_UPNP_PORT", "9197")),
        "test": int(os.environ.get("SIMULATOR_TEST_PORT", "8099")),
        "wake": int(os.environ.get("SIMULATOR_WAKE_PORT", "9")),
    }
    listeners = [
        (_television(), ports["plain"], None),
        (_television(), ports["tls"], _certificate()),
        (_renderer(), ports["upnp"], None),
        (_test_port(), ports["test"], None),
    ]
    for application, port, context in listeners:
        runner = web.AppRunner(application)
        await runner.setup()
        await web.TCPSite(runner, address, port, ssl_context=context).start()
    try:
        await asyncio.get_running_loop().create_datagram_endpoint(WakeListener, local_addr=(address, ports["wake"]))
    except OSError as error:
        print(f"No Wake-on-LAN listener on port {ports['wake']}: {error}", flush=True)
    print(f"Samsung TV simulator ready on {address}: {ports}", flush=True)
    await asyncio.Event().wait()


if __name__ == "__main__":
    asyncio.run(main())
