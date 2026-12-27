#!/usr/bin/env python3
"""A Sonos household simulator for tests.

It serves, for every speaker of a scenario, what a Sonos zone player serves on its control port: the UPnP device
description, the SOAP control endpoints the Home Assistant sonos integration and the Reeve Sonos plugin use, the
battery status page and GENA subscriptions. It is written from the UPnP AV specifications and the behaviour of
Sonos players, uses only the Python standard library, and shares no code with the plugin it tests.

Every speaker also serves two endpoints for the test itself:
  GET  /sim/log    the SOAP actions received so far, as JSON
  POST /sim/reset  back to the scenario as it was loaded
  POST /sim/state  a JSON patch of the scenario: {"speakers": {uid: {...}}, "transports": {uid: {...}},
                   "groups": [...], "favorites": [...]}
"""
import argparse
import copy
import ipaddress
import json
import socket
import struct
import subprocess
import sys
import threading
import urllib.request
import uuid
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from xml.etree import ElementTree
from xml.sax.saxutils import escape, quoteattr

SOAP_NS = "http://schemas.xmlsoap.org/soap/envelope/"
DIDL_OPEN = (
    '<DIDL-Lite xmlns:dc="http://purl.org/dc/elements/1.1/" '
    'xmlns:upnp="urn:schemas-upnp-org:metadata-1-0/upnp/" '
    'xmlns:r="urn:schemas-rinconnetworks-com:metadata-1-0/" '
    'xmlns="urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/">'
)
SERVICES = {
    "/MediaRenderer/AVTransport/Control": "AVTransport",
    "/MediaRenderer/RenderingControl/Control": "RenderingControl",
    "/MediaRenderer/GroupRenderingControl/Control": "GroupRenderingControl",
    "/MediaServer/ContentDirectory/Control": "ContentDirectory",
    "/ZoneGroupTopology/Control": "ZoneGroupTopology",
    "/DeviceProperties/Control": "DeviceProperties",
    "/AlarmClock/Control": "AlarmClock",
    "/SystemProperties/Control": "SystemProperties",
    "/MusicServices/Control": "MusicServices",
}
ACTIONS = {
    "AVTransport": {
        "GetTransportInfo": (["InstanceID"], ["CurrentTransportState", "CurrentTransportStatus", "CurrentSpeed"]),
        "GetPositionInfo": (["InstanceID"], ["Track", "TrackDuration", "TrackMetaData", "TrackURI", "RelTime", "AbsTime", "RelCount", "AbsCount"]),
        "GetMediaInfo": (["InstanceID"], ["NrTracks", "MediaDuration", "CurrentURI", "CurrentURIMetaData", "NextURI", "NextURIMetaData", "PlayMedium", "RecordMedium", "WriteStatus"]),
        "GetTransportSettings": (["InstanceID"], ["PlayMode", "RecQualityMode"]),
        "GetCrossfadeMode": (["InstanceID"], ["CrossfadeMode"]),
        "GetCurrentTransportActions": (["InstanceID"], ["Actions"]),
        "SetPlayMode": (["InstanceID", "NewPlayMode"], []),
        "Play": (["InstanceID", "Speed"], []),
        "Pause": (["InstanceID"], []),
        "Stop": (["InstanceID"], []),
        "Next": (["InstanceID"], []),
        "Previous": (["InstanceID"], []),
        "Seek": (["InstanceID", "Unit", "Target"], []),
        "SetAVTransportURI": (["InstanceID", "CurrentURI", "CurrentURIMetaData"], []),
        "RemoveAllTracksFromQueue": (["InstanceID"], []),
        "AddURIToQueue": (["InstanceID", "EnqueuedURI", "EnqueuedURIMetaData", "DesiredFirstTrackNumberEnqueued", "EnqueueAsNext"], ["FirstTrackNumberEnqueued", "NumTracksAdded", "NewQueueLength"]),
    },
    "RenderingControl": {
        "GetVolume": (["InstanceID", "Channel"], ["CurrentVolume"]),
        "SetVolume": (["InstanceID", "Channel", "DesiredVolume"], []),
        "GetMute": (["InstanceID", "Channel"], ["CurrentMute"]),
        "SetMute": (["InstanceID", "Channel", "DesiredMute"], []),
        "GetBass": (["InstanceID"], ["CurrentBass"]),
        "GetTreble": (["InstanceID"], ["CurrentTreble"]),
        "GetLoudness": (["InstanceID", "Channel"], ["CurrentLoudness"]),
        "GetEQ": (["InstanceID", "EQType"], ["CurrentValue"]),
    },
    "ZoneGroupTopology": {
        "GetZoneGroupState": ([], ["ZoneGroupState"]),
        "GetZoneGroupAttributes": ([], ["CurrentZoneGroupName", "CurrentZoneGroupID", "CurrentZonePlayerUUIDsInGroup", "CurrentMuseHouseholdId"]),
    },
    "DeviceProperties": {
        "GetHouseholdID": ([], ["CurrentHouseholdID"]),
        "GetZoneInfo": ([], ["SerialNumber", "SoftwareVersion", "DisplaySoftwareVersion", "HardwareVersion", "IPAddress", "MACAddress", "CopyrightInfo", "ExtraInfo", "HTAudioIn", "Flags"]),
        "GetZoneAttributes": ([], ["CurrentZoneName", "CurrentIcon", "CurrentConfiguration", "CurrentTargetRoomName"]),
        "GetLEDState": ([], ["CurrentLEDState"]),
        "GetButtonLockState": ([], ["CurrentButtonLockState"]),
    },
    "AlarmClock": {
        "ListAlarms": ([], ["CurrentAlarmList", "CurrentAlarmListVersion"]),
    },
    "ContentDirectory": {
        "Browse": (["ObjectID", "BrowseFlag", "Filter", "StartingIndex", "RequestedCount", "SortCriteria"], ["Result", "NumberReturned", "TotalMatches", "UpdateID"]),
    },
}
PLAY_MODES = ("NORMAL", "REPEAT_ALL", "REPEAT_ONE", "SHUFFLE", "SHUFFLE_NOREPEAT", "SHUFFLE_REPEAT_ONE")
EMPTY_TRANSPORT = {
    "state": "STOPPED", "uri": "", "enqueuedUri": "", "playMode": "NORMAL",
    "track": 0, "tracks": 0, "duration": "0:00:00", "position": "0:00:00",
    "title": None, "artist": None, "album": None, "streamContent": None, "itemClass": "object.item.audioItem.musicTrack",
    "enqueuedTitle": None, "queue": [], "transitionReads": 0,
}


class UpnpError(Exception):
    def __init__(self, code):
        super().__init__(str(code))
        self.code = code


class Household:
    def __init__(self, scenario):
        self.lock = threading.RLock()
        self.scenario = scenario
        self.subscriptions = {}
        self.events = scenario.get("events", False)
        self.reset()

    def reset(self):
        scenario = self.scenario
        self.household_id = scenario.get("householdId", "Sonos_SimulatedHousehold")
        self.speakers = {s["uid"]: dict(s) for s in scenario["speakers"]}
        self.groups = copy.deepcopy(scenario["groups"])
        self.favorites = copy.deepcopy(scenario.get("favorites", []))
        self.transports = {}
        for uid in self.speakers:
            transport = dict(EMPTY_TRANSPORT)
            transport.update(copy.deepcopy(scenario.get("transports", {}).get(uid, {})))
            self.transports[uid] = transport
        self.log = []

    def group_of(self, uid):
        for group in self.groups:
            if uid in group["members"]:
                return group
        raise KeyError(uid)

    def is_coordinator(self, uid):
        return self.group_of(uid)["coordinator"] == uid

    def patch(self, patch):
        with self.lock:
            for uid, values in patch.get("speakers", {}).items():
                self.speakers[uid].update(values)
            for uid, values in patch.get("transports", {}).items():
                self.transports[uid].update(values)
            if "groups" in patch:
                self.groups = patch["groups"]
            if "favorites" in patch:
                self.favorites = patch["favorites"]


def base_url(speaker, request_host):
    host, port = speaker["bind"].rsplit(":", 1)
    if host in ("0.0.0.0", ""):
        host = request_host
    return f"http://{host}:{port}"


def zone_group_state(household, request_host):
    out = ["<ZoneGroupState><ZoneGroups>"]
    for index, group in enumerate(household.groups):
        out.append(f'<ZoneGroup Coordinator="{group["coordinator"]}" ID="{group["coordinator"]}:{index + 1}">')
        for uid in group["members"]:
            speaker = household.speakers[uid]
            location = base_url(speaker, request_host) + "/xml/device_description.xml"
            invisible = ' Invisible="1"' if speaker.get("invisible") else ""
            out.append(
                f'<ZoneGroupMember UUID="{uid}" Location="{location}" ZoneName={quoteattr(speaker["room"])} Icon="" '
                f'Configuration="1" SoftwareVersion="{speaker.get("softwareVersion", "83.1-61240")}" SWGen="2" '
                f'MinCompatibleVersion="82.0-00000" LegacyCompatibleVersion="58.0-00000" BootSeq="12" '
                f'TVConfigurationError="0" HdmiCecAvailable="0" WirelessMode="0" WirelessLeafOnly="0" ChannelFreq="2437" '
                f'BehindWifiExtender="0" WifiEnabled="1" EthLink="1" Orientation="0" RoomCalibrationState="4" '
                f'SecureRegState="3" VoiceConfigState="0" MicEnabled="{1 if speaker.get("micEnabled") else 0}" '
                f'AirPlayEnabled="1" IdleState="1" MoreInfo="" SSLPort="1443" HHSSLPort="1843"{invisible}/>'
            )
        out.append("</ZoneGroup>")
    out.append("</ZoneGroups><VanishedDevices/></ZoneGroupState>")
    return "".join(out)


def device_description(speaker):
    uid = speaker["uid"]
    def service(kind, sid, prefix):
        return (
            f"<service><serviceType>urn:schemas-upnp-org:service:{kind}:1</serviceType>"
            f"<serviceId>urn:upnp-org:serviceId:{sid}</serviceId><controlURL>{prefix}/Control</controlURL>"
            f"<eventSubURL>{prefix}/Event</eventSubURL><SCPDURL>/xml/{sid}1.xml</SCPDURL></service>"
        )
    model = speaker.get("model", "Sonos One")
    return (
        '<?xml version="1.0" encoding="utf-8" ?>'
        '<root xmlns="urn:schemas-upnp-org:device-1-0"><specVersion><major>1</major><minor>0</minor></specVersion>'
        "<device><deviceType>urn:schemas-upnp-org:device:ZonePlayer:1</deviceType>"
        f"<friendlyName>{escape(speaker['bind'].rsplit(':', 1)[0])} - {escape(model)} - {uid}</friendlyName>"
        "<manufacturer>Sonos, Inc.</manufacturer><manufacturerURL>http://www.sonos.com</manufacturerURL>"
        f"<modelNumber>{escape(speaker.get('modelNumber', 'S18'))}</modelNumber>"
        f"<modelDescription>{escape(model)}</modelDescription><modelName>{escape(model)}</modelName>"
        "<modelURL>http://www.sonos.com/products/zoneplayers/S18</modelURL>"
        f"<softwareVersion>{speaker.get('softwareVersion', '83.1-61240')}</softwareVersion>"
        "<swGen>2</swGen><hardwareVersion>1.26.1.7-2.2</hardwareVersion>"
        f"<serialNum>{escape(speaker.get('serial', '00-00-5E-00-53-01:A'))}</serialNum>"
        f"<MACAddress>{escape(speaker.get('mac', '00:00:5E:00:53:01'))}</MACAddress>"
        f"<UDN>uuid:{uid}</UDN>"
        "<minCompatibleVersion>82.0-00000</minCompatibleVersion><legacyCompatibleVersion>58.0-00000</legacyCompatibleVersion>"
        "<apiVersion>1.44.1</apiVersion><minApiVersion>1.1.0</minApiVersion>"
        f"<displayVersion>17.5</displayVersion><extraVersion></extraVersion><nsVersion>1</nsVersion>"
        f"<roomName>{escape(speaker['room'])}</roomName><displayName>{escape(model.replace('Sonos ', ''))}</displayName>"
        "<zoneType>28</zoneType><feature1>0x00000000</feature1><feature2>0x00c03332</feature2><feature3>0x0003502e</feature3>"
        "<seriesid>A101</seriesid><variant>2</variant><internalSpeakerSize>5</internalSpeakerSize>"
        "<memory>1024</memory><flash>1024</flash><ampOnTime>10</ampOnTime><retailMode>0</retailMode>"
        "<SSLPort>1443</SSLPort><securehhSSLPort>1843</securehhSSLPort>"
        "<serviceList>"
        + service("AlarmClock", "AlarmClock", "/AlarmClock")
        + service("MusicServices", "MusicServices", "/MusicServices")
        + service("DeviceProperties", "DeviceProperties", "/DeviceProperties")
        + service("SystemProperties", "SystemProperties", "/SystemProperties")
        + service("ZoneGroupTopology", "ZoneGroupTopology", "/ZoneGroupTopology")
        + "</serviceList><deviceList>"
        "<device><deviceType>urn:schemas-upnp-org:device:MediaServer:1</deviceType>"
        f"<friendlyName>{escape(speaker['room'])} Media Server</friendlyName><manufacturer>Sonos, Inc.</manufacturer>"
        f"<modelName>{escape(model)}</modelName><UDN>uuid:{uid}_MS</UDN><serviceList>"
        + service("ContentDirectory", "ContentDirectory", "/MediaServer/ContentDirectory")
        + service("ConnectionManager", "ConnectionManager", "/MediaServer/ConnectionManager")
        + "</serviceList></device>"
        "<device><deviceType>urn:schemas-upnp-org:device:MediaRenderer:1</deviceType>"
        f"<friendlyName>{escape(speaker['room'])} Media Renderer</friendlyName><manufacturer>Sonos, Inc.</manufacturer>"
        f"<modelName>{escape(model)}</modelName><UDN>uuid:{uid}_MR</UDN><serviceList>"
        + service("RenderingControl", "RenderingControl", "/MediaRenderer/RenderingControl")
        + service("ConnectionManager", "ConnectionManager", "/MediaRenderer/ConnectionManager")
        + service("AVTransport", "AVTransport", "/MediaRenderer/AVTransport")
        + service("Queue", "Queue", "/MediaRenderer/Queue")
        + service("GroupRenderingControl", "GroupRenderingControl", "/MediaRenderer/GroupRenderingControl")
        + "</serviceList></device></deviceList></device></root>"
    )


def service_description(service):
    actions = ACTIONS.get(service, {})
    names = sorted({name for ins, outs in actions.values() for name in ins + outs})
    variables = "".join(
        f'<stateVariable sendEvents="no"><name>A_ARG_TYPE_{name}</name><dataType>string</dataType></stateVariable>'
        for name in names)
    def arguments(names, direction):
        return "".join(
            f"<argument><name>{name}</name><direction>{direction}</direction>"
            f"<relatedStateVariable>A_ARG_TYPE_{name}</relatedStateVariable></argument>" for name in names)
    action_list = "".join(
        f"<action><name>{name}</name><argumentList>{arguments(ins, 'in')}{arguments(outs, 'out')}</argumentList></action>"
        for name, (ins, outs) in actions.items())
    return (
        '<?xml version="1.0" encoding="utf-8" ?><scpd xmlns="urn:schemas-upnp-org:service-1-0">'
        "<specVersion><major>1</major><minor>0</minor></specVersion>"
        f"<serviceStateTable>{variables}</serviceStateTable><actionList>{action_list}</actionList></scpd>"
    )


def track_metadata(transport):
    uri = transport["uri"]
    if not uri or uri.startswith(("x-rincon-stream:", "x-sonos-htastream:")):
        return "NOT_IMPLEMENTED" if uri else ""
    parts = [DIDL_OPEN, '<item id="-1" parentID="-1" restricted="true">']
    parts.append(f'<res protocolInfo="sonos.com-http:*:audio/mpeg:*" duration="{transport["duration"]}">{escape(uri)}</res>')
    if transport.get("streamContent") is not None:
        parts.append(f"<r:streamContent>{escape(transport['streamContent'])}</r:streamContent>")
    parts.append("<upnp:albumArtURI>/getaa?s=1&amp;u=simulated</upnp:albumArtURI>")
    if transport.get("title") is not None:
        parts.append(f"<dc:title>{escape(transport['title'])}</dc:title>")
    parts.append(f"<upnp:class>{transport['itemClass']}</upnp:class>")
    if transport.get("artist") is not None:
        parts.append(f"<dc:creator>{escape(transport['artist'])}</dc:creator>")
    if transport.get("album") is not None:
        parts.append(f"<upnp:album>{escape(transport['album'])}</upnp:album>")
    parts.append("</item></DIDL-Lite>")
    return "".join(parts)


def enqueued_metadata(transport):
    if not transport.get("enqueuedTitle"):
        return ""
    return (
        DIDL_OPEN + '<item id="-1" parentID="-1" restricted="true">'
        f"<dc:title>{escape(transport['enqueuedTitle'])}</dc:title>"
        "<upnp:class>object.item.audioItem.audioBroadcast</upnp:class>"
        '<desc id="cdudn" nameSpace="urn:schemas-rinconnetworks-com:metadata-1-0/">SA_RINCON65031_</desc>'
        "</item></DIDL-Lite>"
    )


def favorite_metadata(favorite):
    if "metadata" in favorite:
        return favorite["metadata"]
    return (
        DIDL_OPEN + f'<item id="{escape(favorite.get("itemId", "-1"))}" parentID="-1" restricted="true">'
        f"<dc:title>{escape(favorite['title'])}</dc:title><upnp:class>{favorite['class']}</upnp:class>"
        '<desc id="cdudn" nameSpace="urn:schemas-rinconnetworks-com:metadata-1-0/">SA_RINCON65031_</desc>'
        "</item></DIDL-Lite>"
    )


def favorites_didl(favorites):
    parts = [DIDL_OPEN]
    for index, favorite in enumerate(favorites):
        parts.append(
            f'<item id="FV:2/{index + 10}" parentID="FV:2" restricted="false">'
            f"<dc:title>{escape(favorite['title'])}</dc:title>"
            "<upnp:class>object.itemobject.item.sonos-favorite</upnp:class>"
            f"<r:ordinal>{index}</r:ordinal>"
            f'<res protocolInfo="{escape(favorite.get("protocolInfo", "x-rincon-mp3radio:*:*:*"))}">{escape(favorite["uri"])}</res>'
            "<upnp:albumArtURI>https://example.invalid/art.png</upnp:albumArtURI>"
            "<r:type>instantPlay</r:type>"
            f"<r:description>{escape(favorite.get('description', ''))}</r:description>"
            f"<r:resMD>{escape(favorite_metadata(favorite))}</r:resMD>"
            "</item>"
        )
    parts.append("</DIDL-Lite>")
    return "".join(parts)


def seconds_of(text):
    hours, minutes, seconds = text.split(":")
    return int(hours) * 3600 + int(minutes) * 60 + int(float(seconds))


def load_queue_track(transport, number):
    queue = transport["queue"]
    track = queue[number - 1]
    transport.update(
        uri=track["uri"], title=track.get("title"), artist=track.get("artist"), album=track.get("album"),
        duration=track.get("duration", "0:03:00"), position="0:00:00", track=number, tracks=len(queue),
        streamContent=None, itemClass="object.item.audioItem.musicTrack",
    )


def title_from_didl(metadata):
    if not metadata:
        return None
    try:
        root = ElementTree.fromstring(metadata)
    except ElementTree.ParseError:
        return None
    node = root.find(".//{http://purl.org/dc/elements/1.1/}title")
    return node.text if node is not None else None


class Speaker:
    def __init__(self, household, uid):
        self.household = household
        self.uid = uid

    @property
    def me(self):
        return self.household.speakers[self.uid]

    @property
    def transport(self):
        return self.household.transports[self.uid]

    def require_coordinator(self):
        if not self.household.is_coordinator(self.uid):
            raise UpnpError(800)

    def invoke(self, service, action, args, request_host):
        handler = getattr(self, f"{service}_{action}", None)
        if handler is None:
            print(f"UNHANDLED {self.uid} {service}#{action} {args}", file=sys.stderr, flush=True)
            raise UpnpError(401)
        return handler(args, request_host) or {}

    def ZoneGroupTopology_GetZoneGroupState(self, args, request_host):
        return {"ZoneGroupState": zone_group_state(self.household, request_host)}

    def ZoneGroupTopology_GetZoneGroupAttributes(self, args, request_host):
        group = self.household.group_of(self.uid)
        return {
            "CurrentZoneGroupName": self.household.speakers[group["coordinator"]]["room"],
            "CurrentZoneGroupID": f"{group['coordinator']}:1",
            "CurrentZonePlayerUUIDsInGroup": ",".join(group["members"]),
            "CurrentMuseHouseholdId": self.household.household_id,
        }

    def DeviceProperties_GetHouseholdID(self, args, request_host):
        return {"CurrentHouseholdID": self.household.household_id}

    def DeviceProperties_GetZoneInfo(self, args, request_host):
        return {
            "SerialNumber": self.me.get("serial", "00-00-5E-00-53-01:A"),
            "SoftwareVersion": self.me.get("softwareVersion", "83.1-61240"),
            "DisplaySoftwareVersion": "17.5", "HardwareVersion": "1.26.1.7-2.2",
            "IPAddress": self.me["bind"].rsplit(":", 1)[0], "MACAddress": self.me.get("mac", "00:00:5E:00:53:01"),
            "CopyrightInfo": "", "ExtraInfo": "", "HTAudioIn": "0", "Flags": "0",
        }

    def DeviceProperties_GetZoneAttributes(self, args, request_host):
        return {"CurrentZoneName": self.me["room"], "CurrentIcon": "", "CurrentConfiguration": "1", "CurrentTargetRoomName": ""}

    def DeviceProperties_GetLEDState(self, args, request_host):
        return {"CurrentLEDState": "On"}

    def DeviceProperties_GetButtonLockState(self, args, request_host):
        return {"CurrentButtonLockState": "Off"}

    def AlarmClock_ListAlarms(self, args, request_host):
        return {"CurrentAlarmList": "<Alarms></Alarms>", "CurrentAlarmListVersion": "RINCON_SIM:1"}

    def RenderingControl_GetVolume(self, args, request_host):
        return {"CurrentVolume": str(self.me.get("volume", 20))}

    def RenderingControl_SetVolume(self, args, request_host):
        volume = int(args["DesiredVolume"])
        if not 0 <= volume <= 100:
            raise UpnpError(402)
        self.me["volume"] = volume

    def RenderingControl_GetMute(self, args, request_host):
        return {"CurrentMute": "1" if self.me.get("mute") else "0"}

    def RenderingControl_SetMute(self, args, request_host):
        if args["DesiredMute"] not in ("0", "1"):
            raise UpnpError(402)
        self.me["mute"] = args["DesiredMute"] == "1"

    def RenderingControl_GetBass(self, args, request_host):
        return {"CurrentBass": str(self.me.get("bass", 0))}

    def RenderingControl_GetTreble(self, args, request_host):
        return {"CurrentTreble": str(self.me.get("treble", 0))}

    def RenderingControl_GetLoudness(self, args, request_host):
        return {"CurrentLoudness": "1"}

    def RenderingControl_GetEQ(self, args, request_host):
        return {"CurrentValue": "0"}

    def begin_transition(self):
        self.transport["transitionReads"] = self.me.get("transitionReads", 0)

    def AVTransport_GetTransportInfo(self, args, request_host):
        state = self.transport["state"]
        if state == "PLAYING" and self.transport["transitionReads"] > 0:
            self.transport["transitionReads"] -= 1
            state = "TRANSITIONING"
        return {"CurrentTransportState": state, "CurrentTransportStatus": "OK", "CurrentSpeed": "1"}

    def AVTransport_GetPositionInfo(self, args, request_host):
        transport = self.transport
        line_in = transport["uri"].startswith(("x-rincon-stream:", "x-sonos-htastream:"))
        return {
            "Track": str(transport["track"]),
            "TrackDuration": "NOT_IMPLEMENTED" if line_in else transport["duration"],
            "TrackMetaData": track_metadata(transport),
            "TrackURI": transport["uri"],
            "RelTime": "NOT_IMPLEMENTED" if line_in else transport["position"],
            "AbsTime": "NOT_IMPLEMENTED", "RelCount": "2147483647", "AbsCount": "2147483647",
        }

    def AVTransport_GetMediaInfo(self, args, request_host):
        transport = self.transport
        return {
            "NrTracks": str(transport["tracks"]), "MediaDuration": "NOT_IMPLEMENTED",
            "CurrentURI": transport["enqueuedUri"] or transport["uri"], "CurrentURIMetaData": enqueued_metadata(transport),
            "NextURI": "", "NextURIMetaData": "", "PlayMedium": "NETWORK", "RecordMedium": "NOT_IMPLEMENTED",
            "WriteStatus": "NOT_IMPLEMENTED",
        }

    def AVTransport_GetTransportSettings(self, args, request_host):
        return {"PlayMode": self.transport["playMode"], "RecQualityMode": "NOT_IMPLEMENTED"}

    def AVTransport_GetCrossfadeMode(self, args, request_host):
        return {"CrossfadeMode": "0"}

    def AVTransport_GetCurrentTransportActions(self, args, request_host):
        return {"Actions": "Set, Stop, Pause, Play, X_DLNA_SeekTime, Next, Previous"}

    def AVTransport_SetPlayMode(self, args, request_host):
        self.require_coordinator()
        if args["NewPlayMode"] not in PLAY_MODES:
            raise UpnpError(712)
        self.transport["playMode"] = args["NewPlayMode"]

    def AVTransport_Play(self, args, request_host):
        self.require_coordinator()
        if not self.transport["uri"]:
            raise UpnpError(701)
        if self.transport["state"] != "PLAYING":
            self.begin_transition()
        self.transport["state"] = "PLAYING"

    def AVTransport_Pause(self, args, request_host):
        self.require_coordinator()
        if self.transport["state"] != "PLAYING":
            raise UpnpError(701)
        self.transport["state"] = "PAUSED_PLAYBACK"

    def AVTransport_Stop(self, args, request_host):
        self.require_coordinator()
        self.transport["state"] = "STOPPED"

    def AVTransport_Next(self, args, request_host):
        self.require_coordinator()
        transport = self.transport
        if not transport["queue"] or transport["track"] >= len(transport["queue"]):
            raise UpnpError(711)
        load_queue_track(transport, transport["track"] + 1)
        self.begin_transition()

    def AVTransport_Previous(self, args, request_host):
        self.require_coordinator()
        transport = self.transport
        if not transport["queue"] or transport["track"] <= 1:
            raise UpnpError(711)
        load_queue_track(transport, transport["track"] - 1)
        self.begin_transition()

    def AVTransport_Seek(self, args, request_host):
        self.require_coordinator()
        transport = self.transport
        if args["Unit"] == "TRACK_NR":
            number = int(args["Target"])
            if not 1 <= number <= len(transport["queue"]):
                raise UpnpError(711)
            load_queue_track(transport, number)
        elif args["Unit"] == "REL_TIME":
            if not transport["uri"] or seconds_of(args["Target"]) > seconds_of(transport["duration"]):
                raise UpnpError(711)
            hours, minutes, seconds = args["Target"].split(":")
            transport["position"] = f"{int(hours)}:{int(minutes):02d}:{int(float(seconds)):02d}"
        else:
            raise UpnpError(710)

    def AVTransport_SetAVTransportURI(self, args, request_host):
        uri = args["CurrentURI"]
        transport = self.transport
        if uri.startswith("x-rincon:"):
            return
        self.require_coordinator()
        transport.update(dict(EMPTY_TRANSPORT, queue=transport["queue"], playMode=transport["playMode"], state=transport["state"]))
        if uri.startswith("x-rincon-queue:"):
            transport["enqueuedUri"] = uri
            transport["tracks"] = len(transport["queue"])
            if transport["queue"]:
                load_queue_track(transport, 1)
        elif uri.startswith(("x-rincon-stream:", "x-sonos-htastream:")):
            transport.update(uri=uri, track=1, tracks=1)
        else:
            title = title_from_didl(args.get("CurrentURIMetaData"))
            transport.update(
                uri=uri, enqueuedUri=uri, enqueuedTitle=title, track=1, tracks=1, title=title,
                itemClass="object.item.audioItem.audioBroadcast", streamContent="",
            )

    def AVTransport_RemoveAllTracksFromQueue(self, args, request_host):
        self.require_coordinator()
        self.transport["queue"] = []
        self.transport["tracks"] = 0

    def AVTransport_AddURIToQueue(self, args, request_host):
        self.require_coordinator()
        title = title_from_didl(args.get("EnqueuedURIMetaData")) or "Queued item"
        queue = self.transport["queue"]
        first = len(queue) + 1
        for number in (1, 2):
            queue.append({
                "uri": f"x-sonos-http:simulated-{first + number - 1}.mp3?sid=1", "title": f"{title} - track {number}",
                "artist": "Simulated Artist", "album": title, "duration": "0:03:00",
            })
        return {"FirstTrackNumberEnqueued": str(first), "NumTracksAdded": "2", "NewQueueLength": str(len(queue))}

    def ContentDirectory_Browse(self, args, request_host):
        if args.get("ObjectID") == "FV:2":
            favorites = self.household.favorites
            return {
                "Result": favorites_didl(favorites), "NumberReturned": str(len(favorites)),
                "TotalMatches": str(len(favorites)), "UpdateID": "1",
            }
        return {"Result": DIDL_OPEN + "</DIDL-Lite>", "NumberReturned": "0", "TotalMatches": "0", "UpdateID": "1"}


def soap_response(service, action, values):
    body = "".join(f"<{name}>{escape(value)}</{name}>" for name, value in values.items())
    return (
        f'<s:Envelope xmlns:s="{SOAP_NS}" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body>'
        f'<u:{action}Response xmlns:u="urn:schemas-upnp-org:service:{service}:1">{body}</u:{action}Response>'
        "</s:Body></s:Envelope>"
    )


def soap_fault(code):
    return (
        f'<s:Envelope xmlns:s="{SOAP_NS}" s:encodingStyle="http://schemas.xmlsoap.org/soap/encoding/"><s:Body><s:Fault>'
        "<faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring><detail>"
        f'<UPnPError xmlns="urn:schemas-upnp-org:control-1-0"><errorCode>{code}</errorCode></UPnPError>'
        "</detail></s:Fault></s:Body></s:Envelope>"
    )


def make_handler(household, uid):
    speaker = Speaker(household, uid)

    class Handler(BaseHTTPRequestHandler):
        protocol_version = "HTTP/1.1"
        server_version = "Linux UPnP/1.0 Sonos/83.1-61240 (ZPS18)"

        def log_message(self, fmt, *args):
            pass

        def request_host(self):
            return (self.headers.get("Host") or "127.0.0.1").rsplit(":", 1)[0]

        def send(self, status, body, content_type='text/xml; charset="utf-8"', headers=None):
            data = body.encode("utf-8")
            self.send_response(status)
            self.send_header("Content-Type", content_type)
            self.send_header("Content-Length", str(len(data)))
            for name, value in (headers or {}).items():
                self.send_header(name, value)
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self):
            with household.lock:
                if self.path == "/xml/device_description.xml":
                    self.send(200, device_description(speaker.me))
                elif self.path.startswith("/xml/") and self.path.endswith("1.xml"):
                    self.send(200, service_description(self.path[len("/xml/"):-len("1.xml")]))
                elif self.path == "/status/batterystatus":
                    battery = speaker.me.get("battery")
                    if battery is None:
                        self.send(404, "<html><body>Error 404</body></html>", "text/html")
                        return
                    self.send(200, (
                        '<?xml version="1.0" ?><ZPSupportInfo><LocalBatteryStatus>'
                        '<Data name="Health">GREEN</Data>'
                        f'<Data name="Level">{battery["level"]}</Data>'
                        '<Data name="Temperature">NORMAL</Data>'
                        f'<Data name="PowerSource">{battery["powerSource"]}</Data>'
                        "</LocalBatteryStatus></ZPSupportInfo>"))
                elif self.path == "/sim/log":
                    self.send(200, json.dumps(household.log), "application/json")
                else:
                    self.send(404, "<html><body>Error 404</body></html>", "text/html")

        def do_POST(self):
            body = self.rfile.read(int(self.headers.get("Content-Length") or 0)).decode("utf-8")
            if self.path == "/sim/reset":
                with household.lock:
                    household.reset()
                self.send(200, "{}", "application/json")
                return
            if self.path == "/sim/state":
                household.patch(json.loads(body))
                self.send(200, "{}", "application/json")
                return
            service = SERVICES.get(self.path)
            if service is None:
                self.send(404, "<html><body>Error 404</body></html>", "text/html")
                return
            action = (self.headers.get("SOAPACTION") or "").strip('"').rsplit("#", 1)[-1]
            try:
                element = ElementTree.fromstring(body).find(f"{{{SOAP_NS}}}Body")[0]
                args = {child.tag: child.text or "" for child in element}
            except (ElementTree.ParseError, TypeError, IndexError):
                self.send(400, "bad request", "text/plain")
                return
            with household.lock:
                household.log.append({"speaker": uid, "service": service, "action": action, "args": args})
                try:
                    values = speaker.invoke(service, action, args, self.request_host())
                except UpnpError as error:
                    self.send(500, soap_fault(error.code))
                    return
                except (KeyError, ValueError):
                    self.send(500, soap_fault(402))
                    return
                changed = not action.startswith(("Get", "List", "Browse"))
            self.send(200, soap_response(service, action, values))
            if changed and household.events:
                notify_all(household)

        def do_SUBSCRIBE(self):
            sid = self.headers.get("SID")
            if sid is None:
                sid = f"uuid:{uid}_sub{uuid.uuid4().hex[:10]}"
                callback = (self.headers.get("CALLBACK") or "").strip("<>")
                with household.lock:
                    household.subscriptions[sid] = {"speaker": uid, "path": self.path, "callback": callback, "seq": 0}
                if household.events:
                    threading.Thread(target=notify, args=(household, sid), daemon=True).start()
            self.send(200, "", headers={"SID": sid, "TIMEOUT": "Second-1200"})

        def do_UNSUBSCRIBE(self):
            with household.lock:
                household.subscriptions.pop(self.headers.get("SID"), None)
            self.send(200, "")

    return Handler


def last_change(namespace, values):
    inner = "".join(f"<{name} {extra}val={quoteattr(value)}/>" for name, extra, value in values)
    return f'<Event xmlns="{namespace}" xmlns:r="urn:schemas-rinconnetworks-com:metadata-1-0/"><InstanceID val="0">{inner}</InstanceID></Event>'


def event_properties(household, subscription):
    uid = subscription["speaker"]
    path = subscription["path"]
    speaker = household.speakers[uid]
    transport = household.transports[uid]
    if path == "/ZoneGroupTopology/Event":
        return {"ZoneGroupState": zone_group_state(household, speaker["bind"].rsplit(":", 1)[0])}
    if path == "/MediaRenderer/RenderingControl/Event":
        return {"LastChange": last_change("urn:schemas-upnp-org:metadata-1-0/RCS/", [
            ("Volume", 'channel="Master" ', str(speaker.get("volume", 20))),
            ("Mute", 'channel="Master" ', "1" if speaker.get("mute") else "0"),
            ("Bass", "", "0"), ("Treble", "", "0"), ("Loudness", 'channel="Master" ', "1"),
        ])}
    if path == "/MediaRenderer/AVTransport/Event":
        return {"LastChange": last_change("urn:schemas-upnp-org:metadata-1-0/AVT/", [
            ("TransportState", "", "TRANSITIONING" if transport["transitionReads"] > 0 else transport["state"]),
            ("CurrentPlayMode", "", transport["playMode"]),
            ("CurrentCrossfadeMode", "", "0"),
            ("NumberOfTracks", "", str(transport["tracks"])),
            ("CurrentTrack", "", str(transport["track"])),
            ("CurrentTrackDuration", "", transport["duration"]),
            ("CurrentTrackURI", "", transport["uri"]),
            ("CurrentTrackMetaData", "", track_metadata(transport)),
            ("r:EnqueuedTransportURI", "", transport["enqueuedUri"]),
            ("r:EnqueuedTransportURIMetaData", "", enqueued_metadata(transport)),
            ("AVTransportURI", "", transport["enqueuedUri"] or transport["uri"]),
        ])}
    return None


def notify(household, sid):
    with household.lock:
        subscription = household.subscriptions.get(sid)
        if subscription is None:
            return
        properties = event_properties(household, subscription)
        if properties is None:
            return
        seq = subscription["seq"]
        subscription["seq"] += 1
        callback = subscription["callback"]
    body = '<e:propertyset xmlns:e="urn:schemas-upnp-org:event-1-0">' + "".join(
        f"<e:property><{name}>{escape(value)}</{name}></e:property>" for name, value in properties.items()
    ) + "</e:propertyset>"
    request = urllib.request.Request(callback, data=body.encode("utf-8"), method="NOTIFY", headers={
        "Content-Type": 'text/xml; charset="utf-8"', "NT": "upnp:event", "NTS": "upnp:propchange", "SID": sid, "SEQ": str(seq),
    })
    try:
        urllib.request.urlopen(request, timeout=3).close()
    except OSError as error:
        print(f"NOTIFY to {callback} failed: {error}", file=sys.stderr, flush=True)


def notify_all(household):
    with household.lock:
        sids = list(household.subscriptions)
    for sid in sids:
        threading.Thread(target=notify, args=(household, sid), daemon=True).start()


def serve_ssdp(household):
    sock = socket.socket(socket.AF_INET, socket.SOCK_DGRAM, socket.IPPROTO_UDP)
    sock.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
    sock.bind(("", 1900))
    sock.setsockopt(socket.IPPROTO_IP, socket.IP_ADD_MEMBERSHIP, struct.pack("4sl", socket.inet_aton("239.255.255.250"), socket.INADDR_ANY))
    while True:
        data, sender = sock.recvfrom(2048)
        text = data.decode("utf-8", "replace")
        if not text.startswith("M-SEARCH") or "urn:schemas-upnp-org:device:ZonePlayer:1" not in text:
            continue
        probe = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        probe.connect(sender)
        own_address = probe.getsockname()[0]
        probe.close()
        for uid, speaker in household.speakers.items():
            host, port = speaker["bind"].rsplit(":", 1)
            if host in ("0.0.0.0", ""):
                host = own_address
            reply_socket = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
            try:
                reply_socket.bind((host, 0))
                reply_socket.sendto((
                    "HTTP/1.1 200 OK\r\nCACHE-CONTROL: max-age = 1800\r\nEXT:\r\n"
                    f"LOCATION: http://{host}:{port}/xml/device_description.xml\r\n"
                    "SERVER: Linux UPnP/1.0 Sonos/83.1-61240 (ZPS18)\r\n"
                    "ST: urn:schemas-upnp-org:device:ZonePlayer:1\r\n"
                    f"USN: uuid:{uid}::urn:schemas-upnp-org:device:ZonePlayer:1\r\n"
                    f"X-RINCON-HOUSEHOLD: {household.household_id}\r\n\r\n").encode("utf-8"), sender)
            finally:
                reply_socket.close()


def give_each_speaker_an_address(speakers):
    listing = subprocess.run(["ip", "-4", "-o", "addr", "show"], check=True, capture_output=True, text=True).stdout
    _, link, _, cidr = next(line.split()[:4] for line in listing.splitlines() if line.split()[1] != "lo")
    own = ipaddress.ip_interface(cidr)
    speakers[0]["bind"] = f"{own.ip}:1400"
    for index, speaker in enumerate(speakers[1:], start=1):
        address = own.network.broadcast_address - 100 + index
        subprocess.run(["ip", "addr", "add", f"{address}/{own.network.prefixlen}", "dev", link], check=True)
        speaker["bind"] = f"{address}:1400"


def keep_only(scenario, uid):
    scenario["speakers"] = [dict(s, bind="0.0.0.0:1400") for s in scenario["speakers"] if s["uid"] == uid]
    scenario["groups"] = [{"coordinator": uid, "members": [uid]}]


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("scenario", help="path of the scenario JSON")
    parser.add_argument("--ssdp", action="store_true", help="answer SSDP searches for ZonePlayer:1 on UDP 1900")
    parser.add_argument("--events", action="store_true", help="send GENA notifications to subscribers")
    parser.add_argument("--loopback-base", metavar="ADDRESS",
                        help="bind the speakers to consecutive loopback addresses from ADDRESS, each on port 1400")
    parser.add_argument("--own-addresses", action="store_true",
                        help="give every speaker an address of its own on the network interface, each on port 1400")
    parser.add_argument("--only", metavar="UID", help="serve only this speaker, in a group of its own")
    options = parser.parse_args()

    with open(options.scenario, encoding="utf-8") as handle:
        scenario = json.load(handle)
    if options.only:
        keep_only(scenario, options.only)
    if options.own_addresses:
        give_each_speaker_an_address(scenario["speakers"])
    if options.loopback_base:
        first = struct.unpack("!I", socket.inet_aton(options.loopback_base))[0]
        for index, speaker in enumerate(scenario["speakers"]):
            speaker["bind"] = socket.inet_ntoa(struct.pack("!I", first + index)) + ":1400"
    household = Household(scenario)
    household.events = household.events or options.events

    for uid, speaker in household.speakers.items():
        host, port = speaker["bind"].rsplit(":", 1)
        server = ThreadingHTTPServer((host, int(port)), make_handler(household, uid))
        server.daemon_threads = True
        threading.Thread(target=server.serve_forever, daemon=True).start()
        print(f"speaker {uid} ({speaker['room']}) listening on {host}:{port}", flush=True)
    if options.ssdp:
        threading.Thread(target=serve_ssdp, args=(household,), daemon=True).start()
    print("Sonos simulator ready", flush=True)
    threading.Event().wait()


if __name__ == "__main__":
    main()
