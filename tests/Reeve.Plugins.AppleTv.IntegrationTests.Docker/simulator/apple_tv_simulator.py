import asyncio
from ipaddress import IPv4Address
import logging
import os
import socket
import time

from aiohttp import web
from google.protobuf.json_format import MessageToDict
from pyatv.auth.hap_session import HAPSession
from pyatv.auth.hap_srp import hkdf_expand
from pyatv.auth.hap_tlv8 import ErrorCode, TlvValue, write_tlv
from pyatv.auth.server_auth import PIN_CODE
from pyatv.const import KeyboardFocusState, RepeatState, ShuffleState
from pyatv.core import mdns
from pyatv.protocols.airplay.channels import DataStreamChannel, EventChannel
from pyatv.protocols.airplay.server_auth import BaseAirPlayServerAuth
from pyatv.protocols.airplay.utils import decode_plist_body, encode_plist_body
from pyatv.protocols.companion.api import SystemStatus
from pyatv.protocols.companion.connection import FrameType
from pyatv.protocols.mrp import messages, protobuf
from pyatv.support.http import BasicHttpServer, HttpResponse
from zeroconf import Zeroconf

from tests.fake_device import companion, mrp

mrp.stub_sleep = time.monotonic
build_set_state = mrp._set_state_message


def set_state_with_enabled_commands(metadata, identifier):
    message = build_set_state(metadata, identifier)
    for command in protobuf.extract_inner(message).supportedCommands.supportedCommands:
        command.enabled = True
    return message


mrp._set_state_message = set_state_with_enabled_commands

DEVICE_NAME = os.environ.get("DEVICE_NAME", "Living Room")
MODEL = "AppleTV14,1"
SEED_MASK = 0xFFFFFFFFFFFFFFFF
RECORDED_COMPANION = [
    "_hidc", "_mcc", "_launchapp", "_tic", "_sessionstart", "_systeminfo", "_touchstart",
    "tvrcsessionstart", "_tistart", "fetchattentionstate", "fetchlaunchableapplicationsevent",
]
RECORDED_MRP = ["send_command", "send_hid_event", "set_volume", "wake_device"]


class World:
    def __init__(self):
        self.reset()

    def reset(self):
        self.received = []
        self.refuse_pairing = False
        self.silent = False
        self.volume_stuck = False
        self.handler_status = None
        self.connections = set()
        self.companion = companion.FakeCompanionState()
        self.companion.rti_text = None
        self.companion.installed_apps = {
            "com.netflix.Netflix": "Netflix",
            "com.apple.TVMusic": "Music",
            "com.google.ios.youtube": "YouTube",
            mrp.PLAYER_IDENTIFIER: "Test app",
        }
        self.mrp = mrp.FakeMrpState()
        self.usecases = {
            "companion": companion.FakeCompanionUseCases(self.companion),
            "mrp": mrp.FakeMrpUseCases(self.mrp),
        }

    def record(self, protocol, name, content):
        self.received.append({"protocol": protocol, "name": name, "content": content})


def jsonable(value):
    if isinstance(value, dict):
        return {str(k): jsonable(v) for k, v in value.items()}
    if isinstance(value, (list, tuple)):
        return [jsonable(v) for v in value]
    if isinstance(value, bytes):
        return value.hex()
    if isinstance(value, float):
        return float(value)
    if isinstance(value, int) and not isinstance(value, bool):
        return int(value)
    return value


class CompanionService(companion.FakeCompanionService):
    def __init__(self, world):
        super().__init__(world.companion)
        self.world = world

    def connection_made(self, transport):
        super().connection_made(transport)
        self.world.connections.add(transport)

    def connection_lost(self, exc):
        self.world.connections.discard(self.transport)
        if self in self.state.rti_clients:
            self.state.rti_clients.remove(self)
            self.state.rti_session_uuid = None
        super().connection_lost(exc)

    def send_to_client(self, frame_type, data):
        if self.transport is not None and not self.world.silent:
            super().send_to_client(frame_type, data)

    def _m3_verify(self, pairing_data):
        if self.world.refuse_pairing:
            refusal = {TlvValue.SeqNo: b"\x04", TlvValue.Error: bytes([ErrorCode.Authentication])}
            self.send_to_client(FrameType.PV_Next, {"_pd": write_tlv(refusal)})
        else:
            super()._m3_verify(pairing_data)

    def handle__mcc(self, message):
        if message["_c"]["_mcc"] == companion.MediaControlCommand.SetVolume.value:
            self.send_response(message, {})
            self.volume_changed(message["_c"]["_vol"] * 100.0)
        else:
            super().handle__mcc(message)


class TunnelledMrpService(mrp.FakeMrpService):
    def __init__(self, world, channel):
        super().__init__(world.mrp, None, asyncio.get_running_loop())
        self.channel = channel

    def send_to_client(self, message):
        if self.channel.transport is not None:
            self.channel.send_protobuf(message)

    def handle_set_volume(self, message, inner):
        if not self.channel.world.volume_stuck:
            super().handle_set_volume(message, inner)

    def handle_send_command(self, message, inner):
        status = self.channel.world.handler_status
        if status is None:
            super().handle_send_command(message, inner)
            return
        result = messages.create(protobuf.SEND_COMMAND_RESULT_MESSAGE, identifier=message.identifier)
        protobuf.extract_inner(result).handlerReturnStatus = protobuf.HandlerReturnStatus.Enum.Value(status)
        self.send_to_client(result)

    def dispatch(self, message):
        name = message.Type.Name(message.type).lower().replace("_message", "")
        getattr(self, f"handle_{name}")(message, protobuf.extract_inner(message))


def recorded(world_of, protocol, name, handler, content_of):
    def wrapper(self, *args):
        world_of(self).record(protocol, name, content_of(*args))
        return handler(self, *args)

    return wrapper


for command in RECORDED_COMPANION:
    setattr(CompanionService, f"handle_{command}", recorded(
        lambda service: service.world, "companion", command,
        getattr(CompanionService, f"handle_{command}"),
        lambda message: jsonable(message.get("_c", {}))))
for command in RECORDED_MRP:
    setattr(TunnelledMrpService, f"handle_{command}", recorded(
        lambda service: service.channel.world, "mrp", command,
        getattr(TunnelledMrpService, f"handle_{command}"),
        lambda message, inner: MessageToDict(inner)))


class ServerDataChannel(DataStreamChannel):
    def __init__(self, world, output_key, input_key):
        super().__init__(output_key, input_key)
        self.world = world
        self.service = None

    def connection_made(self, transport):
        super().connection_made(transport)
        self.world.connections.add(transport)
        self.service = TunnelledMrpService(self.world, self)

    def connection_lost(self, exc):
        self.world.connections.discard(self.transport)
        self.transport = None
        if self.service in self.world.mrp.clients:
            self.world.mrp.clients.remove(self.service)

    def _process_payload(self, message):
        data = message.get("params", {}).get("data")
        for parsed in self.decode_protobufs(data or b""):
            self.service.dispatch(parsed)


class AirPlayService(BasicHttpServer, BaseAirPlayServerAuth):
    def __init__(self, world):
        BaseAirPlayServerAuth.__init__(self, DEVICE_NAME)
        BasicHttpServer.__init__(self, self)
        self.world = world
        self.session_keys = None
        self.encrypting = False
        self.servers = []
        self.add_route("SETUP", ".*", lambda r: asyncio.ensure_future(self.setup(r)))
        self.add_route("RECORD", ".*", lambda r: self.reply(r))
        self.add_route("POST", "^/feedback$", lambda r: self.reply(r))

    def connection_made(self, transport):
        super().connection_made(transport)
        self.world.connections.add(transport)

    def connection_lost(self, exc):
        self.world.connections.discard(self.transport)
        for server in self.servers:
            server.close()

    def enable_encryption(self, output_key, input_key):
        self.session_keys = HAPSession()
        self.session_keys.enable(output_key, input_key)

    def process_received(self, data):
        if self.session_keys is None:
            return data
        self.encrypting = True
        return self.session_keys.decrypt(data)

    def process_sent(self, data):
        return self.session_keys.encrypt(data) if self.encrypting else data

    def handle_pair_verify(self, request):
        if self.world.refuse_pairing:
            return HttpResponse(request.protocol, request.version, 470, "Connection Authorization Required", {}, b"")
        return super().handle_pair_verify(request)

    def reply(self, request, body=None):
        headers = {"CSeq": request.headers.get("CSeq", "0")}
        payload = b""
        if body is not None:
            headers["Content-Type"] = "application/x-apple-binary-plist"
            payload = encode_plist_body(body)
        return HttpResponse(request.protocol, request.version, 200, "OK", headers, payload)

    async def setup(self, request):
        body = decode_plist_body(request.body) or {}
        if "streams" not in body:
            port = await self.listen(lambda: EventChannel(
                self.key("Events-Salt", "Events-Write-Encryption-Key"),
                self.key("Events-Salt", "Events-Read-Encryption-Key")))
            return self.reply(request, {"eventPort": port, "timingPort": 0})

        salt = f"DataStream-Salt{int(body['streams'][0]['seed']) & SEED_MASK}"
        port = await self.listen(lambda: ServerDataChannel(
            self.world,
            self.key(salt, "DataStream-Input-Encryption-Key"),
            self.key(salt, "DataStream-Output-Encryption-Key")))
        return self.reply(request, {"streams": [{"dataPort": port, "streamID": 1, "type": 130}]})

    def key(self, salt, info):
        return hkdf_expand(salt, info, self.shared_key)

    async def listen(self, factory):
        server = await asyncio.get_running_loop().create_server(factory, "0.0.0.0")
        self.servers.append(server)
        return server.sockets[0].getsockname()[1]


class Control:
    def __init__(self, world, ports):
        self.world = world
        self.ports = ports

    async def state(self, _):
        world = self.world
        return web.json_response({
            "ports": self.ports,
            "pin": PIN_CODE,
            "received": world.received,
            "poweredOn": world.companion.powered_on,
            "systemStatus": world.companion.system_status.name,
            "activeApp": world.companion.active_app,
            "openUrl": world.companion.open_url,
            "companionVolume": world.companion.volume,
            "latestCompanionButton": world.companion.latest_button,
            "latestMrpButton": world.mrp.last_button_pressed,
            "keyboardText": world.companion.rti_text,
            "mrpVolume": world.mrp.volume,
            "companionClients": len(world.companion.clients),
            "mrpClients": len(world.mrp.clients),
        })

    async def usecase(self, request):
        body = await request.json()
        arguments = body.get("arguments", {})
        name = body["name"]
        if name == "set_system_status":
            self.world.companion.system_status = SystemStatus[arguments["status"]]
        elif name == "set_keyboard":
            self.world.companion.rti_text = arguments.get("text")
            self.world.companion.rti_session_uuid = b"0123456789abcdef"
            focus = KeyboardFocusState.Focused if arguments["focused"] else KeyboardFocusState.Unfocused
            self.world.companion.rti_focus_state = focus
        elif name == "forget":
            self.world.received.clear()
        elif name == "refuse_pairing":
            self.world.refuse_pairing = arguments["refuse"]
        elif name == "silence":
            self.world.silent = arguments["silent"]
        elif name == "stick_volume":
            self.world.volume_stuck = True
        elif name == "answer_commands_with":
            self.world.handler_status = arguments["status"]
        elif name in ("drop_connections", "reset"):
            for transport in list(self.world.connections):
                transport.abort()
            if name == "reset":
                self.world.reset()
        else:
            if "supported_commands" in arguments:
                arguments["supported_commands"] = [
                    protobuf.CommandInfo_pb2.Command.Value(c) for c in arguments["supported_commands"]]
            for key, states in (("repeat", RepeatState), ("shuffle", ShuffleState)):
                if key in arguments:
                    arguments[key] = states[arguments[key]]
            getattr(self.world.usecases[body["protocol"]], name)(**arguments)
        return web.json_response({})


async def publish(address, companion_port, airplay_port):
    loop = asyncio.get_running_loop()
    zeroconf = Zeroconf(interfaces=[address])
    services = {
        "_companion-link._tcp.local": (companion_port, {"rpMd": MODEL, "rpFl": "0x36782", "rpMRtID": "5D797FD3"}),
        "_airplay._tcp.local": (airplay_port, {
            "model": MODEL, "deviceid": "00:01:02:03:04:05", "osvers": "18.2",
            "features": "0x4A7FDFD5,0x3C177FDE", "flags": "0x244"}),
    }
    for kind, (port, properties) in services.items():
        await mdns.publish(loop, mdns.Service(kind, DEVICE_NAME, IPv4Address(address), port, properties), zeroconf)


async def main():
    logging.basicConfig(level=os.environ.get("LOG_LEVEL", "INFO"))
    loop = asyncio.get_running_loop()
    world = World()
    companion_server = await loop.create_server(
        lambda: CompanionService(world), "0.0.0.0", int(os.environ.get("COMPANION_PORT", "49153")))
    airplay_server = await loop.create_server(
        lambda: AirPlayService(world), "0.0.0.0", int(os.environ.get("AIRPLAY_PORT", "7000")))
    ports = {
        "companion": companion_server.sockets[0].getsockname()[1],
        "airPlay": airplay_server.sockets[0].getsockname()[1],
    }
    address = os.environ.get("ADVERTISED_ADDRESS") or socket.gethostbyname(socket.gethostname())
    await publish(address, ports["companion"], ports["airPlay"])

    control = Control(world, ports)
    app = web.Application()
    app.add_routes([web.get("/state", control.state), web.post("/usecase", control.usecase)])
    runner = web.AppRunner(app)
    await runner.setup()
    await web.TCPSite(runner, "0.0.0.0", int(os.environ.get("CONTROL_PORT", "8080"))).start()
    await asyncio.Event().wait()


asyncio.run(main())
