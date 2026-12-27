#!/usr/bin/env python3
import argparse
import json
import re
import socketserver
import sys
import threading
import urllib.parse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from xml.etree import ElementTree
from xml.sax.saxutils import escape

FAMILIES = {
    "avr-x-2016": {"http": 8080, "description": 60006, "description_path": "/upnp/desc/aios_device/aios_device.xml"},
    "avr-x": {"http": 80, "description": 8080, "description_path": "/description.xml"},
    "avr": {"http": 80, "description": 8080, "description_path": "/description.xml"},
}

MODERN_SOURCES = [
    ("CBL/SAT", "CBL/SAT", "SAT/CBL", "SAT/CBL", True),
    ("DVD", "DVD", "DVD", "DVD", False),
    ("Blu-ray", "Blu-ray", "BD", "BD", True),
    ("GAME", "Game", "GAME", "GAME", True),
    ("AUX1", "AUX1", "AUX1", "AUX1", False),
    ("Media Player", "Media Player", "MPLAY", "MPLAY", True),
    ("CD", "CD", "CD", "CD", True),
    ("TUNER", "Tuner", "TUNER", "TUNER", True),
    ("TV AUDIO", "TV Audio", "TV", "TV", True),
    ("PHONO", "Phono", "PHONO", "PHONO", False),
]
SOURCES = {
    "avr-x-2016": MODERN_SOURCES + [
        ("NETWORK", "HEOS Music", "NET", "NET", True),
        ("Bluetooth", "Bluetooth", "BT", "BT", True),
    ],
    "avr-x": MODERN_SOURCES + [
        ("Online Music", "Online Music", "Online Music", "NET", True),
        ("Internet Radio", "Internet Radio", "Internet Radio", "IRADIO", True),
        ("Media Server", "Media Server", "Media Server", "SERVER", True),
        ("iPod/USB", "iPod/USB", "USB/IPOD", "USB/IPOD", True),
        ("Bluetooth", "Bluetooth", "BT", "BT", True),
    ],
    "avr": [
        ("TUNER", "TUNER", "TUNER", "TUNER", True),
        ("CD", "CD", "CD", "CD", True),
        ("PHONO", "PHONO", "PHONO", "PHONO", False),
        ("NET/USB", "NET/USB", "NET/USB", "NET/USB", True),
        ("DVD", "DVD", "DVD", "DVD", True),
        ("BD", "BD", "BD", "BD", True),
        ("TV", "TV", "TV", "TV", True),
        ("SAT/CBL", "SAT/CBL", "SAT/CBL", "SAT/CBL", True),
        ("GAME", "GAME", "GAME", "GAME", False),
    ],
}
NETWORK_AUDIO_SELECT_CODES = {"NET", "IRADIO", "SERVER", "USB/IPOD", "BT", "NET/USB", "FAVORITES", "SPOTIFY"}

SURROUND_AFTER_SELECT = {
    "MOVIE": "Dolby Surround",
    "MUSIC": "DTS Neo:6 Music",
    "GAME": "PLII Game",
    "AUTO": "Auto",
    "STANDARD": "Standard",
    "DIRECT": "Direct",
    "PURE DIRECT": "Pure Direct",
    "STEREO": "Stereo",
    "DOLBY DIGITAL": "Dolby Digital",
    "DTS SURROUND": "DTS Surround",
    "MCH STEREO": "Multi Ch Stereo",
    "ROCK ARENA": "Rock Arena",
    "JAZZ CLUB": "Jazz Club",
    "MONO MOVIE": "Mono Movie",
    "MATRIX": "Matrix",
    "VIDEO GAME": "Video Game",
    "VIRTUAL": "Virtual",
}

TRACKS = [
    ("When Your Lover Has Gone", "Ben Webster", "Ben Webster Meets Oscar Peterson"),
    ("Blue in Green", "Miles Davis", "Kind of Blue"),
    ("Naima", "John Coltrane", "Giant Steps"),
]

MIN_VOLUME = 0.0
MAX_VOLUME = 98.0


class Zone:
    def __init__(self, source):
        self.on = False
        self.source = source
        self.volume = 30.0
        self.mute = False


class Receiver:
    def __init__(self, family, zones, manufacturer, model, name, serial):
        self.family = family
        self.manufacturer = manufacturer
        self.model = model
        self.name = name
        self.serial = serial
        self.lock = threading.RLock()
        self.sources = [
            {"func": f, "name": n, "status": s, "select": c, "use": u} for f, n, s, c, u in SOURCES[family]
        ]
        first = self.sources[0]["select"]
        self.zones = [Zone(first) for _ in range(zones)]
        self.surround = "Stereo"
        self.all_zone_stereo = False
        self.playing = True
        self.track = 0
        self.reachable = True
        self.listeners = set()
        self.telnet_connected = threading.Event()
        self.requests = []

    def source_by_select(self, code):
        return next((s for s in self.sources if s["select"] == code), None)

    def status_source(self, zone):
        source = self.source_by_select(zone.source)
        return source["status"] if source else zone.source

    def device_power(self):
        return "ON" if any(z.on for z in self.zones) else "STANDBY"

    def network_audio_active(self):
        main = self.zones[0]
        return main.on and main.source in NETWORK_AUDIO_SELECT_CODES

    def emit(self, line):
        for listener in list(self.listeners):
            listener(line)

    @staticmethod
    def volume_code(volume):
        doubled = int(round(volume * 2))
        return f"{doubled // 2:02d}" + ("5" if doubled % 2 else "")

    @staticmethod
    def decibel(volume):
        return volume - 80.0

    def reported_volume(self, index):
        volume = self.zones[index].volume
        if volume == MIN_VOLUME:
            return "--"
        return f"{self.decibel(volume):.1f}" if index == 0 else f"{self.decibel(volume):.0f}"

    def set_power(self, index, on):
        zone = self.zones[index]
        if zone.on == on:
            return
        before = self.device_power()
        zone.on = on
        prefix = "ZM" if index == 0 else f"Z{index + 1}"
        self.emit(prefix + ("ON" if on else "OFF"))
        if self.device_power() != before:
            self.emit("PW" + self.device_power())

    def standby(self):
        for index in range(len(self.zones)):
            self.set_power(index, False)

    def set_volume(self, index, volume):
        zone = self.zones[index]
        zone.volume = max(MIN_VOLUME, min(MAX_VOLUME, round(volume * 2) / 2))
        prefix = "MV" if index == 0 else f"Z{index + 1}"
        self.emit(prefix + self.volume_code(zone.volume))

    def set_mute(self, index, mute):
        self.zones[index].mute = mute
        prefix = "MU" if index == 0 else f"Z{index + 1}MU"
        self.emit(prefix + ("ON" if mute else "OFF"))

    def set_source(self, index, code):
        if self.source_by_select(code) is None:
            return
        self.zones[index].source = code
        if index == 0:
            self.playing = True
        self.emit(("SI" if index == 0 else f"Z{index + 1}") + code)

    def set_surround(self, mode):
        if mode not in SURROUND_AFTER_SELECT:
            return
        self.surround = SURROUND_AFTER_SELECT[mode]
        self.emit("MS" + self.surround.upper())

    def apply(self, command):
        command = command.strip()
        with self.lock:
            return self._apply(command)

    def _apply(self, command):
        main = self.zones[0]
        if command == "PW?":
            return ["PW" + self.device_power()]
        if command == "PWON":
            self.set_power(0, True)
        elif command == "PWSTANDBY":
            self.standby()
        elif command == "ZM?":
            return ["ZM" + ("ON" if main.on else "OFF")]
        elif command in ("ZMON", "ZMOFF"):
            self.set_power(0, command == "ZMON")
        elif command == "MV?":
            return ["MV" + self.volume_code(main.volume), "MVMAX 98"]
        elif command == "MVUP":
            self.set_volume(0, main.volume + 0.5)
        elif command == "MVDOWN":
            self.set_volume(0, main.volume - 0.5)
        elif re.fullmatch(r"MV\d{2,3}", command):
            self.set_volume(0, self.parse_volume(command[2:]))
        elif command == "MU?":
            return ["MU" + ("ON" if main.mute else "OFF")]
        elif command in ("MUON", "MUOFF"):
            self.set_mute(0, command == "MUON")
        elif command == "SI?":
            return ["SI" + main.source]
        elif command.startswith("SI"):
            self.set_source(0, command[2:])
        elif command == "MS?":
            return ["MS" + self.surround.upper()]
        elif command.startswith("MS"):
            self.set_surround(command[2:])
        elif command in ("MNZST ON", "MNZST OFF"):
            self.all_zone_stereo = command.endswith("ON")
            self.emit(command)
        elif command == "NS9A":
            self.playing = True
        elif command == "NS9B":
            self.playing = True
        elif command == "NS9C":
            self.playing = False
        elif re.fullmatch(r"Z[23].*", command) and int(command[1]) <= len(self.zones):
            return self._apply_zone(int(command[1]) - 1, command[2:])
        return []

    def _apply_zone(self, index, rest):
        zone = self.zones[index]
        prefix = f"Z{index + 1}"
        if rest == "?":
            return [prefix + ("ON" if zone.on else "OFF"), prefix + zone.source, prefix + self.volume_code(zone.volume)]
        if rest == "MU?":
            return [prefix + "MU" + ("ON" if zone.mute else "OFF")]
        if rest in ("ON", "OFF"):
            self.set_power(index, rest == "ON")
        elif rest in ("MUON", "MUOFF"):
            self.set_mute(index, rest == "MUON")
        elif rest == "UP":
            self.set_volume(index, zone.volume + 1)
        elif rest == "DOWN":
            self.set_volume(index, zone.volume - 1)
        elif re.fullmatch(r"\d{2,3}", rest):
            self.set_volume(index, self.parse_volume(rest))
        else:
            self.set_source(index, rest)
        return []

    @staticmethod
    def parse_volume(code):
        return int(code[:2]) + (0.5 if len(code) == 3 and code[2] == "5" else 0.0)

    def skip_track(self, step):
        with self.lock:
            self.track = (self.track + step) % len(TRACKS)
            self.playing = True

    def snapshot(self):
        with self.lock:
            return {
                "family": self.family,
                "power": self.device_power(),
                "surround": self.surround,
                "allZoneStereo": self.all_zone_stereo,
                "playing": self.playing,
                "track": self.track,
                "zones": [
                    {"on": z.on, "source": z.source, "volume": z.volume, "decibel": self.decibel(z.volume), "mute": z.mute}
                    for z in self.zones
                ],
                "sources": self.sources,
                "requests": list(self.requests),
            }


def tag(name, text):
    return f"<{name}>{escape(str(text))}</{name}>"


def value(name, text):
    return f"<{name}><value>{escape(str(text))}</value></{name}>"


def app_command(receiver, name):
    zones = receiver.zones
    if name == "GetFriendlyName":
        return tag("friendlyname", receiver.name)
    if name == "GetAllZonePowerStatus":
        return "".join(tag(f"zone{i + 1}", "ON" if z.on else "OFF") for i, z in enumerate(zones))
    if name == "GetAllZoneSource":
        return "".join(
            f"<zone{i + 1}>{tag('source', receiver.status_source(z))}</zone{i + 1}>" for i, z in enumerate(zones))
    if name == "GetAllZoneVolume":
        return "".join(
            f"<zone{i + 1}>{tag('volume', receiver.reported_volume(i))}<state>variable</state>"
            f"<limit>OFF</limit><disptype>ABSOLUTE</disptype>{tag('dispvalue', z.volume)}</zone{i + 1}>"
            for i, z in enumerate(zones))
    if name == "GetAllZoneMuteStatus":
        return "".join(tag(f"zone{i + 1}", "on" if z.mute else "off") for i, z in enumerate(zones))
    if name == "GetSurroundModeStatus":
        return tag("surround", receiver.surround.ljust(63))
    if name == "GetRenameSource":
        rows = "".join(
            f"<list>{tag('name', s['func'])}{tag('rename', s['name'].ljust(16))}</list>" for s in receiver.sources)
        return f"<functionrename>{rows}</functionrename>"
    if name == "GetDeletedSource":
        rows = "".join(
            f"<list>{tag('name', s['func'])}{tag('FuncName', s['func'])}{tag('use', 1 if s['use'] else 0)}</list>"
            for s in receiver.sources)
        return f"<functiondelete>{rows}</functiondelete>"
    if name == "GetAutoStandby":
        return "<list><listvalue><zone>Main</zone><value>60</value></listvalue></list>"
    if name == "GetDimmer":
        return "<value>0</value>"
    if name == "GetECO":
        return "<status>1</status><mode>2</mode><pwondefault>3</pwondefault><display>2</display>"
    if name == "GetToneControl":
        return ("<status>0</status><adjust></adjust><basslevel></basslevel><bassvalue></bassvalue>"
                "<treblelevel></treblelevel><treblevalue></treblevalue>")
    return None


def app_command_response(receiver, body):
    text = re.sub(r"<\?xml[^>]*\?>", "", body)
    root = ElementTree.fromstring(f"<requests>{text}</requests>")
    answers = []
    for request in root.findall("tx"):
        commands = request.findall("cmd")
        if len(commands) > 5:
            return '<?xml version="1.0" encoding="utf-8" ?>\n<rx><error>2</error></rx>'
        for command in commands:
            answer = app_command(receiver, (command.text or "").strip())
            answers.append("<error>2</error>" if answer is None else f"<cmd>{answer}</cmd>")
    return '<?xml version="1.0" encoding="utf-8" ?>\n<rx>\n' + "\n".join(answers) + "\n</rx>"


def device_info(receiver):
    zones = ""
    for index in range(len(receiver.zones)):
        sources = "".join(
            f"<Source>{tag('FuncName', s['func'])}{tag('DefaultName', s['name'])}</Source>" for s in SOURCE_DEFAULTS(receiver))
        zones += (f"<DeviceZoneCapabilities><Zone><No>{index}</No></Zone>"
                  f"<InputSource><Control>1</Control><List>{sources}</List></InputSource></DeviceZoneCapabilities>")
    version = "0301" if receiver.family == "avr-x-2016" else "0210"
    return ('<?xml version="1.0" encoding="utf-8" ?>\n<Device_Info><DeviceInfoVers>0001</DeviceInfoVers>'
            f"{tag('CommApiVers', version)}<BrandCode>{0 if receiver.manufacturer == 'Denon' else 1}</BrandCode>"
            f"<CategoryName>AV RECEIVER</CategoryName>{tag('ModelName', receiver.model)}"
            f"<MacAddress>0005CD000001</MacAddress>{tag('DeviceZones', len(receiver.zones))}{zones}</Device_Info>")


def SOURCE_DEFAULTS(receiver):
    defaults = {f: n for f, n, _, _, _ in SOURCES[receiver.family]}
    return [{"func": s["func"], "name": defaults[s["func"]]} for s in receiver.sources]


def status_lists(receiver, with_hidden):
    functions = "".join(tag("value", s["func"]) for s in receiver.sources)
    renames = "".join(f"<value>{tag('value', s['name'].ljust(12))}</value>" for s in receiver.sources)
    deletes = "".join(tag("value", "USE" if s["use"] else "DEL") for s in receiver.sources)
    return (f"<InputFuncList>{functions}</InputFuncList><RenameSource>{renames}</RenameSource>"
            + (f"<SourceDelete>{deletes}</SourceDelete>" if with_hidden else ""))


def absent_zone_status():
    return ('<?xml version="1.0" encoding="utf-8" ?>\n<item><Zone><value></value></Zone>'
            f"{value('Power', '')}<InputFuncList></InputFuncList><RenameSource></RenameSource>"
            f"{value('InputFuncSelect', '')}{value('MasterVolume', ' 0')}{value('Mute', '')}</item>")


def zone_status(receiver, index):
    zone = receiver.zones[index]
    surround = value("SurrMode", receiver.surround.ljust(30)) if index == 0 else ""
    return ('<?xml version="1.0" encoding="utf-8" ?>\n<item><Zone><value></value></Zone>'
            f"{value('Power', 'ON' if zone.on else 'OFF')}"
            f"{status_lists(receiver, receiver.family != 'avr')}{value('InputFuncSelect', receiver.status_source(zone))}"
            f"<VolumeDisplay><value>Absolute</value></VolumeDisplay>{surround}"
            f"{value('MasterVolume', receiver.reported_volume(index))}"
            f"{value('Mute', 'on' if zone.mute else 'off')}</item>")


def main_zone(receiver):
    zone = receiver.zones[0]
    legacy = receiver.family == "avr"
    source = receiver.source_by_select(zone.source)
    selected = receiver.status_source(zone) if legacy or not source else source["name"]
    name = "" if legacy else value("FriendlyName", receiver.name)
    return ('<?xml version="1.0" encoding="utf-8" ?>\n<item>'
            f"{name}{value('Power', receiver.device_power())}"
            f"{value('ZonePower', 'ON' if zone.on else 'OFF')}{status_lists(receiver, True) if legacy else ''}"
            f"{value('InputFuncSelect', selected)}"
            f"{value('selectSurround', receiver.surround.ljust(30))}"
            f"{value('MasterVolume', receiver.reported_volume(0))}"
            f"{value('Mute', 'on' if zone.mute else 'off')}</item>")


def network_audio(receiver):
    if receiver.network_audio_active() and receiver.playing:
        title, artist, album = TRACKS[receiver.track]
        lines = ["Now Playing", title, artist, "", album, "", "", "", "", ""]
    else:
        lines = ["Network", "Favorites", "Internet Radio", "Media Server", "", "", "", "", "   [    0/3  ]", ""]
    return ('<?xml version="1.0" encoding="utf-8" ?>\n<item><szLine>'
            + "".join(tag("value", line) for line in lines) + "</szLine></item>")


def description(receiver):
    def device(device_type, serial):
        return (f"<device>{tag('deviceType', device_type)}{tag('friendlyName', receiver.name)}"
                f"{tag('manufacturer', receiver.manufacturer)}{tag('modelName', receiver.model)}"
                + (tag("serialNumber", receiver.serial) if serial else "") + "{nested}</device>")

    renderer = device("urn:schemas-upnp-org:device:MediaRenderer:1", receiver.family != "avr-x-2016")
    if receiver.family == "avr-x-2016":
        server = device("urn:schemas-upnp-org:device:MediaServer:1", True)
        nested = f"<deviceList>{renderer.format(nested='')}{server.format(nested='')}</deviceList>"
        body = device("urn:schemas-denon-com:device:AiosDevice:1", True).format(nested=nested)
    else:
        body = renderer.format(nested="")
    return ('<?xml version="1.0" encoding="utf-8"?>\n<root xmlns="urn:schemas-upnp-org:device-1-0">'
            f"<specVersion><major>1</major><minor>0</minor></specVersion>{body}</root>")


NOT_DEFINED = ("<html><head><title>Document Error: Data follows</title></head><body>"
               "<h2>Access Error: Data follows</h2><p>Form is not defined</p></body></html>")


class Handler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    receiver = None
    role = "device"

    def log_message(self, *args):
        pass

    def send_body(self, body, status=200, content_type="text/xml"):
        data = body.encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def read_body(self):
        return self.rfile.read(int(self.headers.get("Content-Length") or 0)).decode("utf-8")

    def do_GET(self):
        self.route("GET", "")

    def do_POST(self):
        self.route("POST", self.read_body())

    def route(self, method, body):
        receiver = self.receiver
        if self.role == "control":
            return self.control(method, body)
        if not receiver.reachable:
            self.close_connection = True
            self.connection.close()
            return
        path, _, query = self.path.partition("?")
        query = urllib.parse.unquote(query)
        with receiver.lock:
            receiver.requests.append(f"{method} {path}" + (f"?{query}" if query else ""))
            answer = self.answer(method, path, query, body)
        if answer is None:
            self.send_body(NOT_DEFINED, 404, "text/html")
        else:
            self.send_body(answer)

    def answer(self, method, path, query, body):
        receiver = self.receiver
        if self.role == "description":
            return description(receiver) if path == FAMILIES[receiver.family]["description_path"] else None
        modern = receiver.family != "avr"
        if path == "/goform/Deviceinfo.xml":
            return device_info(receiver) if modern else None
        if path == "/goform/AppCommand.xml" and method == "POST":
            return app_command_response(receiver, body) if modern else None
        if path == "/goform/formiPhoneAppDirect.xml":
            receiver.apply(query)
            return ""
        if path == "/goform/formiPhoneAppPower.xml":
            return self.zone_command(query, {"PowerOn": lambda i: receiver.set_power(i, True),
                                             "PowerStandby": lambda i: receiver.set_power(i, False)})
        if path == "/goform/formiPhoneAppMute.xml":
            return self.zone_command(query, {"MuteOn": lambda i: receiver.set_mute(i, True),
                                             "MuteOff": lambda i: receiver.set_mute(i, False)})
        if path == "/goform/formiPhoneAppVolume.xml":
            zone, _, decibel = query.partition("+")
            receiver.set_volume(int(zone) - 1, float(decibel) + 80.0)
            return ""
        if receiver.family == "avr-x-2016":
            return None
        if path == "/goform/formMainZone_MainZoneXmlStatus.xml":
            return zone_status(receiver, 0)
        if path == "/goform/formMainZone_MainZoneXml.xml":
            return main_zone(receiver)
        match = re.fullmatch(r"/goform/formZone([23])_Zone\1XmlStatus\.xml", path)
        if match:
            number = int(match.group(1))
            return zone_status(receiver, number - 1) if number <= len(receiver.zones) else absent_zone_status()
        if path == "/goform/formNetAudio_StatusXml.xml":
            return network_audio(receiver)
        if path == "/NetAudio/index.put.asp" and method == "POST":
            form = urllib.parse.parse_qs(body)
            command = (form.get("cmd0") or [""])[0]
            if command == "PutNetAudioCommand/CurDown":
                receiver.skip_track(1)
            elif command == "PutNetAudioCommand/CurUp":
                receiver.skip_track(-1)
            return ""
        return None

    def zone_command(self, query, actions):
        zone, _, action = query.partition("+")
        if action in actions and zone.isdigit() and 1 <= int(zone) <= len(self.receiver.zones):
            actions[action](int(zone) - 1)
            return ""
        return None

    def control(self, method, body):
        receiver = self.receiver
        if method == "GET" and self.path == "/state":
            return self.send_body(json.dumps(receiver.snapshot()), content_type="application/json")
        if method == "GET" and self.path == "/telnet":
            return self.send_body("", 200 if receiver.telnet_connected.wait(20) else 504)
        if method == "POST" and self.path == "/panel":
            for line in body.splitlines():
                receiver.apply(line)
        elif method == "POST" and self.path == "/rename":
            change = json.loads(body)
            with receiver.lock:
                for source in receiver.sources:
                    if source["func"] == change["func"]:
                        source["name"] = change.get("name", source["name"])
                        source["use"] = change.get("use", source["use"])
        elif method == "POST" and self.path == "/reachable":
            receiver.reachable = json.loads(body)
        elif method == "POST" and self.path == "/forget-requests":
            with receiver.lock:
                receiver.requests.clear()
        else:
            return self.send_body("", 404)
        return self.send_body(json.dumps(receiver.snapshot()), content_type="application/json")


class TelnetHandler(socketserver.BaseRequestHandler):
    receiver = None

    def handle(self):
        receiver = self.receiver
        write_lock = threading.Lock()

        def send(line):
            try:
                with write_lock:
                    self.request.sendall((line + "\r").encode("ascii", "replace"))
            except OSError:
                pass

        receiver.listeners.add(send)
        receiver.telnet_connected.set()
        try:
            pending = b""
            while True:
                data = self.request.recv(1024)
                if not data:
                    return
                pending += data
                while b"\r" in pending:
                    line, _, pending = pending.partition(b"\r")
                    command = line.decode("ascii", "replace").strip()
                    with receiver.lock:
                        receiver.requests.append(f"TELNET {command}")
                    for answer in receiver.apply(command):
                        send(answer)
        except OSError:
            return
        finally:
            receiver.listeners.discard(send)
            if not receiver.listeners:
                receiver.telnet_connected.clear()


class TelnetServer(socketserver.ThreadingTCPServer):
    allow_reuse_address = True
    daemon_threads = True


def serve_http(receiver, bind, port, role):
    handler = type("BoundHandler", (Handler,), {"receiver": receiver, "role": role})
    server = ThreadingHTTPServer((bind, port), handler)
    server.daemon_threads = True
    threading.Thread(target=server.serve_forever, daemon=True).start()
    return server


def main():
    parser = argparse.ArgumentParser(description="A stateful simulator of a Denon or Marantz network AV receiver.")
    parser.add_argument("--bind", default="0.0.0.0")
    parser.add_argument("--family", choices=sorted(FAMILIES), default="avr-x-2016")
    parser.add_argument("--zones", type=int, choices=(1, 2, 3), default=2)
    parser.add_argument("--manufacturer", default="Denon")
    parser.add_argument("--model", default="AVC-X3700H")
    parser.add_argument("--name", default="Living Room")
    parser.add_argument("--serial", default="SIM0000000001")
    parser.add_argument("--http-port", type=int)
    parser.add_argument("--description-port", type=int)
    parser.add_argument("--telnet-port", type=int, default=23)
    parser.add_argument("--control-port", type=int, default=9099)
    arguments = parser.parse_args()

    family = FAMILIES[arguments.family]
    receiver = Receiver(arguments.family, arguments.zones, arguments.manufacturer, arguments.model, arguments.name,
                        arguments.serial)
    serve_http(receiver, arguments.bind, arguments.http_port or family["http"], "device")
    serve_http(receiver, arguments.bind, arguments.description_port or family["description"], "description")
    serve_http(receiver, arguments.bind, arguments.control_port, "control")
    telnet_handler = type("BoundTelnetHandler", (TelnetHandler,), {"receiver": receiver})
    telnet = TelnetServer((arguments.bind, arguments.telnet_port), telnet_handler)
    print("Denon AVR simulator ready", flush=True)
    try:
        telnet.serve_forever()
    except KeyboardInterrupt:
        sys.exit(0)


if __name__ == "__main__":
    main()
