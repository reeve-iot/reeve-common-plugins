"""A HomeKit bridge built on HAP-python, with an HTTP side door for tests.

The side door reads the accessory-side value of every characteristic and changes
one from the accessory side, the way a person pressing a button on the device would.
"""

import json
import os
import signal
import threading
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

from pyhap.accessory import Accessory, Bridge
from pyhap.accessory_driver import AccessoryDriver
from pyhap.const import (
    CATEGORY_FAN,
    CATEGORY_GARAGE_DOOR_OPENER,
    CATEGORY_LIGHTBULB,
    CATEGORY_OUTLET,
    CATEGORY_SENSOR,
    CATEGORY_SWITCH,
    CATEGORY_THERMOSTAT,
    CATEGORY_WINDOW_COVERING,
)

HAP_PORT = int(os.environ.get("HAP_PORT", "51826"))
CONTROL_PORT = int(os.environ.get("CONTROL_PORT", "8080"))
PINCODE = os.environ.get("HAP_PINCODE", "031-45-154").encode()
STATE_FILE = os.environ.get("HAP_STATE_FILE", "/tmp/hap-simulator.state")
ADVERTISE = os.environ.get("HAP_ADVERTISE", "0") == "1"


class SimAccessory(Accessory):
    category = CATEGORY_SENSOR

    def __init__(self, driver, name, services, links=(), category=None):
        super().__init__(driver, name)
        if category is not None:
            self.category = category
        self.set_info_service(
            firmware_revision="1.2.3", manufacturer="Reeve Test", model=name.replace(" ", ""), serial_number="SIM-" + name.replace(" ", "")
        )
        self.named = {}
        for key, service_name, chars, initial in services:
            service = self.add_preload_service(service_name, chars=chars, unique_id=key)
            for char_name, value in initial.items():
                service.get_characteristic(char_name).set_value(value)
            self.named[key] = service
        for key, source, target in links:
            self._link(self.named[key], source, target)

    @staticmethod
    def _link(service, source, target):
        current = service.get_characteristic(target)
        service.get_characteristic(source).setter_callback = current.set_value


def build_bridge(driver):
    bridge = Bridge(driver, "Reeve Test Bridge")
    accessories = [
        SimAccessory(driver, "Color Lamp", [
            ("light", "Lightbulb", ["On", "Brightness", "Hue", "Saturation"],
             {"On": False, "Brightness": 40, "Hue": 120, "Saturation": 100}),
        ], category=CATEGORY_LIGHTBULB),
        SimAccessory(driver, "White Lamp", [
            ("light", "Lightbulb", ["On", "Brightness", "ColorTemperature"],
             {"On": True, "Brightness": 80, "ColorTemperature": 250}),
        ], category=CATEGORY_LIGHTBULB),
        SimAccessory(driver, "Plain Lamp", [
            ("light", "Lightbulb", ["On"], {"On": False}),
        ], category=CATEGORY_LIGHTBULB),
        SimAccessory(driver, "Power Strip", [
            ("left", "Outlet", ["On", "OutletInUse", "Name"], {"On": True, "OutletInUse": True, "Name": "Left Socket"}),
            ("right", "Outlet", ["On", "OutletInUse", "Name"], {"On": False, "OutletInUse": False, "Name": "Right Socket"}),
        ], category=CATEGORY_OUTLET),
        SimAccessory(driver, "Wall Switch", [
            ("switch", "Switch", ["On"], {"On": False}),
        ], category=CATEGORY_SWITCH),
        SimAccessory(driver, "Thermostat", [
            ("thermostat", "Thermostat",
             ["CurrentHeatingCoolingState", "TargetHeatingCoolingState", "CurrentTemperature", "TargetTemperature",
              "TemperatureDisplayUnits", "CurrentRelativeHumidity", "CoolingThresholdTemperature",
              "HeatingThresholdTemperature"],
             {"CurrentHeatingCoolingState": 1, "TargetHeatingCoolingState": 1, "CurrentTemperature": 19.5,
              "TargetTemperature": 21.0, "TemperatureDisplayUnits": 0, "CurrentRelativeHumidity": 45,
              "CoolingThresholdTemperature": 25.0, "HeatingThresholdTemperature": 18.0}),
        ], category=CATEGORY_THERMOSTAT),
        SimAccessory(driver, "Climate Sensor", [
            ("temperature", "TemperatureSensor", ["CurrentTemperature"], {"CurrentTemperature": 22.5}),
            ("humidity", "HumiditySensor", ["CurrentRelativeHumidity"], {"CurrentRelativeHumidity": 51}),
            ("light", "LightSensor", ["CurrentAmbientLightLevel"], {"CurrentAmbientLightLevel": 320.5}),
            ("battery", "BatteryService", ["BatteryLevel", "ChargingState", "StatusLowBattery"],
             {"BatteryLevel": 87, "ChargingState": 0, "StatusLowBattery": 0}),
        ]),
        SimAccessory(driver, "Hall Motion", [
            ("motion", "MotionSensor", ["MotionDetected"], {"MotionDetected": False}),
            ("occupancy", "OccupancySensor", ["OccupancyDetected"], {"OccupancyDetected": 1}),
        ]),
        SimAccessory(driver, "Door Contact", [
            ("contact", "ContactSensor", ["ContactSensorState", "StatusLowBattery", "StatusTampered"],
             {"ContactSensorState": 1, "StatusLowBattery": 1, "StatusTampered": 0}),
        ]),
        SimAccessory(driver, "Leak Sensor", [
            ("leak", "LeakSensor", ["LeakDetected"], {"LeakDetected": 0}),
        ]),
        SimAccessory(driver, "Air Monitor", [
            ("air", "AirQualitySensor", ["AirQuality", "PM2.5Density", "PM10Density", "VOCDensity"],
             {"AirQuality": 2, "PM2.5Density": 12, "PM10Density": 20, "VOCDensity": 150}),
            ("co2", "CarbonDioxideSensor", ["CarbonDioxideDetected", "CarbonDioxideLevel"],
             {"CarbonDioxideDetected": 0, "CarbonDioxideLevel": 640}),
        ]),
        SimAccessory(driver, "Smoke Alarm", [
            ("smoke", "SmokeSensor", ["SmokeDetected"], {"SmokeDetected": 0}),
            ("co", "CarbonMonoxideSensor", ["CarbonMonoxideDetected", "CarbonMonoxideLevel"],
             {"CarbonMonoxideDetected": 0, "CarbonMonoxideLevel": 3}),
        ]),
        SimAccessory(driver, "Front Door", [
            ("lock", "LockMechanism", ["LockCurrentState", "LockTargetState"],
             {"LockCurrentState": 1, "LockTargetState": 1}),
        ], links=[("lock", "LockTargetState", "LockCurrentState")]),
        SimAccessory(driver, "Blind", [
            ("cover", "WindowCovering",
             ["CurrentPosition", "TargetPosition", "PositionState", "HoldPosition", "CurrentHorizontalTiltAngle",
              "TargetHorizontalTiltAngle"],
             {"CurrentPosition": 30, "TargetPosition": 30, "PositionState": 2, "CurrentHorizontalTiltAngle": 0,
              "TargetHorizontalTiltAngle": 0}),
        ], links=[("cover", "TargetPosition", "CurrentPosition"),
                  ("cover", "TargetHorizontalTiltAngle", "CurrentHorizontalTiltAngle")],
            category=CATEGORY_WINDOW_COVERING),
        SimAccessory(driver, "Garage", [
            ("door", "GarageDoorOpener", ["CurrentDoorState", "TargetDoorState", "ObstructionDetected"],
             {"CurrentDoorState": 1, "TargetDoorState": 1, "ObstructionDetected": False}),
        ], links=[("door", "TargetDoorState", "CurrentDoorState")], category=CATEGORY_GARAGE_DOOR_OPENER),
        SimAccessory(driver, "Ceiling Fan", [
            ("fan", "Fanv2", ["Active", "RotationSpeed", "SwingMode", "RotationDirection"],
             {"Active": 1, "RotationSpeed": 50, "SwingMode": 0, "RotationDirection": 0}),
        ], category=CATEGORY_FAN),
        SimAccessory(driver, "Desk Fan", [
            ("fan", "Fan", ["On", "RotationSpeed"], {"On": False, "RotationSpeed": 25}),
        ], category=CATEGORY_FAN),
        SimAccessory(driver, "Sprinkler", [
            ("valve", "Valve", ["Active", "InUse", "ValveType"], {"Active": 0, "InUse": 0, "ValveType": 1}),
        ], links=[("valve", "Active", "InUse")]),
        SimAccessory(driver, "Alarm", [
            ("alarm", "SecuritySystem", ["SecuritySystemCurrentState", "SecuritySystemTargetState"],
             {"SecuritySystemCurrentState": 3, "SecuritySystemTargetState": 3}),
        ], links=[("alarm", "SecuritySystemTargetState", "SecuritySystemCurrentState")]),
    ]
    for accessory in accessories:
        bridge.add_accessory(accessory)
    return bridge, {accessory.display_name: accessory for accessory in accessories}


def find_characteristic(accessories, accessory, service, characteristic):
    return accessories[accessory].named[service].get_characteristic(characteristic)


def snapshot(accessories):
    return {
        name: {
            key: {char.display_name: char.value for char in service.characteristics}
            for key, service in accessory.named.items()
        }
        for name, accessory in accessories.items()
    }


def make_handler(driver, accessories):
    class Handler(BaseHTTPRequestHandler):
        def log_message(self, format, *args):
            pass

        def _reply(self, status, body):
            data = json.dumps(body).encode()
            self.send_response(status)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(data)))
            self.end_headers()
            self.wfile.write(data)

        def do_GET(self):
            if self.path == "/health":
                self._reply(200, {"paired": driver.state.paired})
            elif self.path == "/state":
                self._reply(200, snapshot(accessories))
            else:
                self._reply(404, {"error": "not found"})

        def do_POST(self):
            request = json.loads(self.rfile.read(int(self.headers.get("Content-Length", "0"))) or b"{}")
            if self.path == "/set":
                try:
                    char = find_characteristic(
                        accessories, request["accessory"], request["service"], request["characteristic"])
                except (KeyError, ValueError) as error:
                    self._reply(404, {"error": repr(error)})
                    return
                done = threading.Event()

                def apply():
                    char.set_value(request["value"])
                    done.set()

                driver.loop.call_soon_threadsafe(apply)
                done.wait(5)
                self._reply(200, {"value": char.value})
            else:
                self._reply(404, {"error": "not found"})

    return Handler


def main():
    driver = AccessoryDriver(
        port=HAP_PORT, persist_file=STATE_FILE, pincode=PINCODE, listen_address="0.0.0.0", advertise=ADVERTISE)
    bridge, accessories = build_bridge(driver)
    driver.add_accessory(accessory=bridge)
    control = ThreadingHTTPServer(("0.0.0.0", CONTROL_PORT), make_handler(driver, accessories))
    threading.Thread(target=control.serve_forever, daemon=True).start()
    signal.signal(signal.SIGTERM, driver.signal_handler)
    driver.start()


if __name__ == "__main__":
    main()
