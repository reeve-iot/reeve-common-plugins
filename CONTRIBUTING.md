# Contributing

## Prerequisites

- The .NET 11 SDK.
- Docker, only for the `*.IntegrationTests.Docker` suites.

Every package restores from nuget.org. No credentials are needed.

## Building

```bash
dotnet build ReeveCommonPlugins.slnx -c Release
```

Projects under `src/` build with the trim and AOT analyzers, and their trim and AOT warnings fail the build.
Serialize JSON through a `JsonSerializerContext` in the plugin (with `GenerationMode.Metadata` when a type holds
`object`) or a `JsonNode`, and use the `JsonTypeInfo<T>` overloads of the settings store.

## Testing

The unit tests run against in-process fakes and need nothing else:

```bash
dotnet test ReeveCommonPlugins.slnx -c Release --filter "FullyQualifiedName!~IntegrationTests"
```

To run one plugin's tests, pass its test project, for example
`dotnet test tests/Reeve.Plugins.Nut.Tests -c Release`.

The Android TV tests start `tests/Reeve.Plugins.AndroidTvRemote.Simulator`, a simulated TV on loopback ports, in the test
process; they need no Docker.

The Broadlink tests start simulated devices from `tests/Reeve.Plugins.Broadlink.Simulator` on loopback UDP ports and
need nothing else.

The LG ThinQ tests run against `tests/Reeve.Plugins.LgThinQ.Simulator`, a simulated ThinQ Connect cloud in the test
process: its HTTP API and an MQTT server on a loopback port that asks for the client certificate it issued. It is loaded
with Home Assistant's fixtures and shares no code with the plugin.

The UniFi Protect tests start `tests/Reeve.Plugins.UniFiProtect.Simulator`, a stand-in console on a loopback port, in
the test process; they need no Docker.

The `*.IntegrationTests.Docker` suites (Apple TV, DLNA, Denon, MQTT clients, ntfy, Samsung TV, Sonos and HomeKit) start
real servers in containers with Testcontainers; the Apple TV, Denon and Sonos suites start simulators, because none of
these devices runs in a container. They need a Docker daemon: when none is reachable they skip, and in CI (`CI=true`) they
fail. The Samsung TV suite builds its simulated TV from
`tests/Reeve.Plugins.SamsungTv.IntegrationTests.Docker/simulator`; where a proxy re-signs TLS, put its CA as `ca.crt`
beside the copy of that Dockerfile in the test output:

```bash
dotnet test tests/Reeve.Plugins.Ntfy.IntegrationTests.Docker -c Release
dotnet test tests/Reeve.Plugins.DLNA.IntegrationTests.Docker -c Release
dotnet test tests/Reeve.Plugins.AppleTv.IntegrationTests.Docker -c Release
dotnet test tests/Reeve.Plugins.DenonAvr.IntegrationTests.Docker -c Release
dotnet test tests/Reeve.Plugins.SamsungTv.IntegrationTests.Docker -c Release
dotnet test tests/Reeve.Plugins.Sonos.IntegrationTests.Docker -c Release
dotnet test tests/Reeve.Plugins.HomeKitController.IntegrationTests.Docker -c Release
dotnet test tests/Reeve.Plugins.MqttClients.IntegrationTests.Docker -c Release
```

The Apple TV suite builds a simulated Apple TV from its `simulator/` folder and talks to the container by its own
address, which works on Linux only. `APPLE_TV_SIM_IMAGE` names a prebuilt image to use instead.

The HomeKit suite builds its accessory simulator, a bridge on [HAP-python](https://github.com/ikalchev/HAP-python)
under `Simulator/`, into an image, which installs HAP-python from PyPI. Two variables replace that build:
`HOMEKIT_SIM_IMAGE` names an image built ahead of time from the same `Simulator/` directory, and `HOMEKIT_SIM_PYTHON`
names a Python interpreter that has HAP-python installed, which runs the simulator as a process without Docker.

Some tests drive real hardware or your own services and are skipped unless their variables are set:

| Tests | Variables |
|---|---|
| Cast, `RealDeviceCastE2ETests` | `CAST_E2E_HOST`, optional `CAST_E2E_PORT` (8009); the playback test also needs `CAST_E2E_MEDIA=1` and `CAST_E2E_MEDIA_URL`, an MP4 the device can fetch |
| DLNA, `RealDeviceDlnaE2ETests` | `DLNA_E2E_RENDERER_URL`, and `DLNA_E2E_MEDIA_URL` for playback |
| ntfy, `LiveNtfyE2ETests` | `NTFY_E2E_SERVER_URL`, `NTFY_E2E_TOPIC`, optional `NTFY_E2E_TOKEN`, which must also be able to read the topic |
| Midea, the real-device tests | `MIDEA_E2E_HOST`, `MIDEA_E2E_DEVICE_ID`, `MIDEA_E2E_TOKEN`, `MIDEA_E2E_KEY`; `MIDEA_E2E_ALLOW_WRITE=1` moves a setpoint and restores it, `MIDEA_E2E_ALLOW_CLOUD=1` fetches credentials from the cloud. The handshake test against a captured reply needs `MIDEA_TEST_TOKEN`, `MIDEA_TEST_KEY` and `MIDEA_TEST_HANDSHAKE_REPLY` |
| Bambu Lab, `RealPrinterE2ETests` | `BAMBU_E2E_HOST`, `BAMBU_E2E_SERIAL`, `BAMBU_E2E_ACCESS_CODE`, `BAMBU_E2E_FINGERPRINT`, optional `BAMBU_E2E_PORT` (8883); `BAMBU_E2E_ALLOW_WRITE=1` switches the chamber light and restores it |
| ONVIF, `RealCameraE2ETests` | `ONVIF_E2E_HOST`, optional `ONVIF_E2E_PORT` (80), and `ONVIF_E2E_USERNAME` with `ONVIF_E2E_PASSWORD`; reads only |
| Zigbee2MQTT, the broker tests | A broker at `TEST_MQTT_HOST` (default `localhost`) and `MQTT_PORT` (default 1884), with `TEST_MQTT_USERNAME` and `TEST_MQTT_PASSWORD` |

The ONVIF tests run the plugin against `tests/Reeve.Plugins.Onvif.Simulator`, an ONVIF camera that shares no code with
the plugin and can misbehave in the ways cameras do. It also runs on its own, and each line on its standard input
reports a state:

```bash
dotnet run --project tests/Reeve.Plugins.Onvif.Simulator -c Release -- --port 8580
motion RuleEngine/CellMotionDetector/Motion VideoSourceConfigurationToken=vsc_vs0 IsMotion=true
```

`--without-events` starts a camera without an event service.

The Reolink tests run the plugin against `tests/Reeve.Plugins.Reolink.Simulator`, an HTTP server that answers like a
Reolink camera, doorbell or recorder and shares no code with the plugin. It also runs on its own, for example to point
another client at it:

```bash
dotnet run --project tests/Reeve.Plugins.Reolink.Simulator -c Release -- --profile camera --port 8580
```

The profiles are `camera`, `doorbell` and `nvr`. `POST /sim/state` changes what a channel detects, for example
`{"channel":0,"motion":true,"ai":{"people":true},"visitor":true}`, and `GET /sim/received` lists the commands the
device received.

CI (`.github/workflows/ci.yml`) runs on every push to `main`, on every pull request and once a night. The job
`build-and-test` builds the selected projects and runs their unit tests one project after the other, aborting a test that
hangs for more than five minutes. The job `integration-tests` runs the selected Docker suites. In both, a failing
project does not stop the ones after it, and the job fails at the end.

### Which tests run

The first CI job, `changes`, selects the projects that a change touches, and the other two jobs build and test only
those. `tools/test-selection` makes the selection from the project files, so there is no list to maintain:

- A file belongs to the project whose folder holds it, whatever the file is: a Dockerfile, a simulator script or a
  fixture counts too.
- A file outside that folder belongs to every project whose project file names it, for example one under `src/Shared/` or
  a helper linked from another test project.
- A project that references a selected project is selected as well.

| Change | Tests that run |
|---|---|
| One plugin | Its unit tests and the Docker suites that reference it |
| The tests of one plugin | Those tests, and the suites that link the changed file |
| A file under `src/Shared/` | The tests of every plugin that links it |
| `docs/`, a Markdown file in the root, `LICENSE`, `renovate.json`, `.coderabbit.yaml`, `.gitignore` | None |
| Anything else: `Directory.Packages.props` and the other shared build files, the solution, `.github/`, `tools/`, a deleted or renamed project, a path no project uses | All |

The summary of the run lists the selected projects and the reason for each. To see the selection for a branch, commit and
run:

```bash
git diff --name-only --no-renames -z origin/main...HEAD | dotnet run --project tools/test-selection -- changed
```

The selection refuses two things with an error: an `Include` that starts with an MSBuild property other than
`$(MSBuildThisFileDirectory)` or `$(MSBuildProjectDirectory)`, and a `.props` or `.targets` file under `src/` or `tests/`.
Write the path relative to the project, and keep shared build files in the root or under `tools/`.

A pull request is compared with its base. A push to `main` is compared with the last green run on `main`, so a plugin
whose tests failed stays selected until a run is green; with no usable green run every test runs. The workflow itself
decides that a change of `tools/` or `.github/` runs every test, so a fault in the selection cannot deselect its own
tests.

The nightly run and a run started by hand run every test; the nightly run is empty when `main` has not changed since the
last green one. The tag of a single plugin runs the tests that reference that plugin and is refused when the plugin has no
unit test project. A `vX.Y.Z` tag runs every test.

A job with nothing selected is skipped, which counts as a success; when the selection itself fails, both jobs fail. A
selected project that is missing from `ReeveCommonPlugins.slnx`, a test project that holds no test, and, when every test
runs, a solution entry without a project fail the job.

### SonarQube Cloud

The `build-and-test` job also uploads a SonarQube Cloud analysis when the `SONAR_TOKEN` secret is present. On a pull
request the analysis covers the selected projects, which hold every changed file. SonarQube Cloud counts a file without
coverage data as uncovered, so `main` is analysed only by a run of every test, at the latest by the nightly one.

The project uses the built-in **Sonar way comprehensive** quality profile, and everything else about the analysis lives in
`.github/sonarqube/SonarQube.Analysis.xml`, which the scanner reads through `/s:`: the coverage settings and the rules
the repository turns off. SonarQube Cloud raises only rules scoped to test code in the test projects.

| Rule | Why it is off |
|---|---|
| S108 empty block | An empty `catch` of a named exception is the deliberate form here, and the rule asks for a comment, which the code does not carry. Swallowing a generic exception is still caught by S2486. |
| S3267 loop to LINQ | A plain loop is kept where it allocates less; the choice is not a defect. |
| S3358 nested ternary | Style only. |
| S2325 could be static | Duplicates CA1822, which the build already reports. |
| S3265 bitwise on a non-flags enum | External APIs, such as Npgsql's `NpgsqlDbType.Array`, compose values of a non-flags enum by bitwise or; that is their API. |
| S1994 loop counter not in the condition | Flags the `for (var attempt = 1; ; attempt++)` retry form. |
| S3871 exception type not public | Internal exceptions that never leave the assembly are deliberate. |
| S1075 hard-coded path | Flags documented default paths and URIs. |
| S2094 empty class | Flags marker types. |
| S2699 test without an assertion | Tests prove behaviour through awaited signals and shared helpers that the rule does not recognise. |
| S3236 caller information passed explicitly | A guard on a member of an argument passes the argument's name, so `ParamName` names a parameter, as S3928 asks. |
| S6667 exception not passed to the log call | An expected condition, such as a timeout the code waits for or a lost race, is logged as a sentence; its stack trace says nothing. |
| S107 too many parameters | Constructors take their injected dependencies, and internal helpers take the state they work on explicitly. A parameter object made only to lower the count adds a type without making the code clearer. |

A rule is turned off here, with its reason in this table, never in the SonarQube Cloud quality profile. A single
finding that is wrong, or one the code keeps on purpose, is marked as a false positive or won't fix in SonarQube Cloud.

No method may exceed a cognitive complexity of 15 (S3776). The rule is on in SonarQube Cloud and reports on the pull request; split the method rather than raising the limit.

## Layout

```text
src/Reeve.Plugins.<Name>/             one plugin: its project, reeve-plugin.json manifest and README
src/Shared/                           source files compiled into several plugins
tests/Reeve.Plugins.<Name>.Tests/     unit tests
tests/*.IntegrationTests.Docker/      suites that drive real servers in containers
tests/Reeve.Plugins.AndroidTvRemote.Simulator/  a simulated Android TV, used by its tests and runnable on its own
tests/Reeve.Plugins.Broadlink.Simulator/  a Broadlink device simulator that the Broadlink tests run against
tests/Reeve.Plugins.LgThinQ.Simulator/ a simulated ThinQ Connect cloud, HTTP API and MQTT push, used by the LG ThinQ tests
tests/Reeve.Plugins.Reolink.Simulator/ a simulated Reolink device, used by the Reolink tests and runnable on its own
tests/Reeve.Plugins.UniFiProtect.Simulator/ a simulated UniFi Protect console, used by its tests and runnable on its own
tests/Reeve.Plugins.Onvif.Simulator/  a simulated ONVIF camera, used by the ONVIF tests and runnable on its own
docs/                                 architecture, operations, per-plugin reference, FAQ
tools/third-party-notices/            the generator of each plugin's notices file
tools/test-selection/                 selects the tests that CI runs for a change
Directory.Packages.props              every package version, including the Reeve SDK
Directory.Build.props                 shared build settings (net11.0, analyzers, notices)
ReeveCommonPlugins.slnx               the solution
```

A file under `src/Shared/` is linked into each plugin project that uses it and compiled into that plugin's own
assembly, so a change to it reaches users only with a new release of each of those plugins.

## Writing a plugin

A plugin that gets its manifest wrong usually still builds and passes its tests, and then fails at install or at
runtime. Keep these in step:

- The assembly name (the project name, unless the project sets `AssemblyName`) equals the manifest's
  `dllAssetName`. The release signs and hashes exactly that file, and the backend loads it by that name.
- The manifest's `pluginTypeId` equals the factory's `PluginTypeId`. It is also the OCI repository name and the
  prefix of the plugin's release tags.
- The manifest's `permissions` and `hosts` equal the factory's `RequestedPermissions` and `RequestedHosts`.
- Every plugin project keeps `<EnableDynamicLoading>true</EnableDynamicLoading>`. Without it the build emits no
  `.deps.json`, and the backend cannot resolve the plugin's dependencies.

[Plugin conventions](docs/architecture/plugin-conventions.md) explains why these matter, and what a plugin must do
at runtime: host lists, replicas, load contexts, state and source time.

Package versions live only in `Directory.Packages.props`; do not set one in a plugin project. The Reeve SDK packages
share `<ReeveSdkVersion>` (including `Reeve.PluginAuthoring.TestKit`), `Reeve.Ble.Decoding` has
`<ReeveBleDecodingVersion>`, and the workflow contracts have `<ReeveWorkflowVersion>`. `reeve-plugindev pack` stamps
each build's `minSdkVersion` as the higher of the committed value and the resolved `Reeve.PluginAbstractions`, so
raising the SDK version raises the lowest host the plugin installs on. Move the pin and the `minSdkVersion` of every
manifest together: the release fails its floor check when a build's `minSdkVersion` differs from the committed one.
Canonical tokens from `Reeve.Contracts` are `const string` values compiled into the plugin: when a Reeve release
changes one, move the SDK version and release the affected plugins again.

## Adding a plugin

1. Create `src/Reeve.Plugins.<Name>/Reeve.Plugins.<Name>.csproj` and `tests/Reeve.Plugins.<Name>.Tests/`, and add
   both projects to `ReeveCommonPlugins.slnx`. Copying a similar plugin is the quickest start. The release workflow
   expects the project file to carry the name of its directory.
2. Write the factory, the plugin class and `reeve-plugin.json`, and choose the `pluginTypeId`.
3. Add a `README.md` next to the source (what it does, configuration, permissions, troubleshooting), a page under
   `docs/reference/`, and a row in the plugin tables of `README.md`, `docs/operations/README.md` and
   `docs/reference/README.md`.

CI finds every test project under `tests/`, and the release workflow finds every plugin from its
`src/*/reeve-plugin.json`, so nothing else needs registering.

## Third-party code

Each plugin's artifact carries a generated `THIRD-PARTY-NOTICES.md`; see
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) for how it is built and how copied code is declared.

The Android TV plugin implements the Android TV Remote protocol itself, from its description in prose, Google's
published pairing definition (Apache-2.0) and the behaviour of an independent client against the plugin's simulator.
`androidtvremote2` states that parts of it are copied from and based on
`farshid616/Android-TV-Remote-Controller-Python`, which is GPL. So neither of them, nor any other implementation of
the protocol, may be read for or copied into the plugin or its simulator; running one as a separate program to check
interoperability is fine. The simulator under `tests/` shares no code with the plugin, so the two check each other;
keep it that way.

The Apple TV plugin uses `AppleTvControlLibrary` unmodified. pyatv's RAOP modules are not used: they build on RAOP-Player,
whose tree carries GPL-2.0 code, so do not port streaming from them.

The Reolink plugin implements the device's HTTP API itself. The capability mapping follows Home Assistant's
`reolink` integration (Apache-2.0), and the HTTP commands and replies were checked against the HTTP part of reolink-aio
(MIT). Release 0.9.11, which predates that project's `baichuan` package, already has every one of them. The `baichuan`
package states that it is based on neolink (AGPL-3.0), so nothing in it is read, copied or translated, and the plugin
does not speak the Baichuan protocol.

The ONVIF plugin writes its SOAP and WS-Discovery messages by hand from the ONVIF specifications and the OASIS and W3C
standards they name. ONVIF's WSDL and XSD files may be copied only unmodified with their notice, so neither they nor
anything generated from them is kept here. Which features a camera offers and how its events are followed comes from
Home Assistant's `onvif` integration (Apache-2.0), and the vendor event topics from onvif-parsers (Apache-2.0).
WSDiscovery (LGPL-3.0-or-later), which that integration uses, must not be read for or copied into the plugin. The
simulator under `tests/` builds and reads its messages on its own, so the two check each other; keep it that way.

The Samsung TV plugin ports the behaviour of Home Assistant's `samsungtv` integration (Apache-2.0) and implements
the TV's protocol from its description. `samsungtvws` (LGPL-3.0, with an encrypted-pairing module derived from
SmartCrypto, AGPL-3.0) is a reference only: no code may be copied or translated from it. The plugin is checked
against a simulated TV that the unchanged library also drives.

The HomeKit plugin's SRP client is rewritten from aiohomekit's `crypto/srp.py` (Apache-2.0) and checked against it.
The rest of its protocol layer (pairing messages, session encryption, HTTP framing) copies no project's code; its
behaviour is compared with aiohomekit and HAP-python. Ed25519 and X25519 come from BouncyCastle.Cryptography (MIT).
Apple's HomeKit Accessory Protocol specification comes under a licence of its own and is not a source for this
repository. The plugin's mapping of services onto devices is ported from Home Assistant's `homekit_controller`
integration (Apache-2.0). HAP-python (Apache-2.0) is its test-time simulator and ships in no artifact. HomeKitDotNet
(AGPL-3.0) must not be read for or copied into the plugin.

Some upstream projects are references only. openHAB's `mideaac` binding (EPL-2.0) and ESPHome's Noise frame helper
(GPL-3.0) are read for behaviour, and no code may be copied from them. The Midea protocol layer and the ESPHome
Noise transport are written from scratch; the Midea appliance semantics and cloud client are ported from msmart-ng
(MIT). The Meross device semantics are ported from meross_lan (MIT), whose recorded device traces are the fixtures
of the Meross tests. The Noise transport is checked against the cacophony test vectors, and
X25519 comes from BouncyCastle.Cryptography (MIT).

The Home Connect plugin ports the behaviour of Home Assistant's `home_connect` integration and the requests of its library
aiohomeconnect (both Apache-2.0). The stand-in server of its tests shares no code with the plugin; keep it that way. The
local protocol library `homeconnect-websocket` states no licence, so nothing may be copied from it. Never commit a Home
Connect client ID or secret.

The Bambu Lab plugin takes its printer model, print stage, nozzle and report field tables, the rules that read them
and the request formats from ha-bambulab (MIT), and its tests replay the printer reports recorded there. Bambu Studio
(AGPL-3.0) is a reference only: no code and no file is copied from it, which is why the plugin ships no Bambu Lab
certificate and pins the printer's own certificate instead.

The Broadlink protocol layer and product table are ported from broadlink-async (MIT), and the polling, learning and
reading rules from Home Assistant's Broadlink integration (Apache-2.0). The Broadlink simulator under `tests/` is
written from the protocol description and shares no code with the plugin, so the two check each other; keep it that
way.

The LG ThinQ plugin ports the requests, error codes, country table and profile rules of LG's `thinqconnect` SDK 1.0.14
(Apache-2.0) and the device mapping of Home Assistant's `lg_thinq` integration (Apache-2.0), both rewritten in C#. Its
test fixtures are that integration's, and the expected values and command payloads were recorded from the unchanged
SDK. Projects that emulate LG's cloud on the local network, and the GPL-licensed .NET library, are not sources: do not
read them for the plugin or copy from them. The simulator under `tests/` shares no code with the plugin.

The Denon and Marantz plugin implements the receiver's HTTP and telnet protocol itself. Its source, sound mode and
telnet event tables are ported from denonavr (MIT) and its state and volume mapping from Home Assistant's `denonavr`
integration (Apache-2.0); the recorded responses under `tests/Reeve.Plugins.DenonAvr.Tests/Recorded` are denonavr's
test data.

The UniFi Protect client is written from Ubiquiti's OpenAPI document for the Protect integration API, which is not
kept in this repository. The rules for what a sensor can measure and for partial and already ended event updates come
from uiprotect (MIT), and the choice of devices and the light behaviour from Home Assistant's UniFi Protect
integration (Apache-2.0); all of it is rewritten. The simulator under `tests/` shares no code with the plugin.

## Proposing a change

Open a pull request against `main`. Keep it to one topic, update the documentation the change affects in the same
pull request, and make sure CI is green. A change that users will notice gets a line in `CHANGELOG.md`.

CodeRabbit reviews a pull request once, when it is opened against `main`. Later pushes are not reviewed automatically:
comment `@coderabbitai review` to review the commits since the last review, or `@coderabbitai full review` to review the
whole change again. Pull requests from Renovate are skipped. Its settings live in `.coderabbit.yaml`.

## Releasing

A release is cut by pushing a tag:

- `vX.Y.Z` releases every plugin at version X.Y.Z. Use a version that no plugin has been released at yet: a version
  already on ghcr.io is never pushed again, so that plugin would keep its earlier build.
- `<pluginTypeId>/vX.Y.Z`, for example `nut/v1.0.1`, releases only that plugin.

`CHANGELOG.md` must have a section for the tag before it is pushed: `## X.Y.Z - YYYY-MM-DD` for a `v` tag, or
`## <pluginTypeId> X.Y.Z - YYYY-MM-DD` for a single plugin. The release fails without it. Push at most three release
tags at once: GitHub starts no workflow for a push that carries more.

The release workflow (`.github/workflows/release.yml`) then:

1. Runs the CI: every test for a `v` tag, the tests of the plugin for a single one.
2. Packs each plugin with `reeve-plugindev pack` and signs every build with the official Reeve publisher key
   (ML-DSA-65), as `--signed-by reeve`. The signature covers a digest of every file in the build
   (`reeve-build-v1:`), not only the entry DLL. A release without that key fails; there are no unsigned
   releases. The packed manifest carries a `declared` section that `pack` writes from the built assembly (the
   factory, the workflow blocks and the alert subscribers); the source manifest never has one, and the release fails
   when the packed manifest lacks it.
3. Pushes each plugin to `ghcr.io/reeve-iot/reeve-common-plugins/<pluginTypeId>:X.Y.Z` with oras. The config blob
   (`application/vnd.reeve.plugin.config.v1+json`) is the packed `reeve-plugin.json`, and the layer
   (`application/vnd.reeve.plugin.layer.v1.tar`) holds `net11.0/` with the plugin assembly, its dependencies and its
   `THIRD-PARTY-NOTICES.md`. A version that is already on ghcr.io is skipped.
4. Creates the GitHub Release, with that CHANGELOG section as its notes and each plugin's manifest and layer
   attached.

A failed run can be re-run: published versions are skipped, and an existing GitHub Release gets its assets
replaced. In a fork, a release tag runs only the CI.

The signing key is the secret `REEVE_PLUGIN_SIGNING_KEY` of the GitHub Environment `release`, which the packing job
runs in. It is an environment secret only, with no repository-level copy. A maintainer creates that environment once,
before the first tag, with the secret and a deployment rule that admits only the release tags (`v*` and `*/v*`), as
a tag rule, not a branch rule. The maintainer also creates a tag ruleset that restricts who may create `v*` and
`*/v*` tags.

A package that a release creates on ghcr.io starts private, and no Reeve host can pull it. After the first release
of a plugin, a maintainer sets its package to public once: all thirteen after `v1.0.0`, then one for each plugin
added later.

The Reeve marketplace offers a new version once the official
[plugin index](https://github.com/reeve-iot/reeve-index) lists it.

Renovate keeps the NuGet packages and the GitHub Actions current. The Reeve SDK and workflow packages, the
`Reeve.PluginDev` version and the oras version and checksum in `release.yml`, and the container images of the Docker
test fixtures are bumped by hand.

A fork cannot sign with the official key. To build a plugin artifact yourself, pack it unsigned:

```bash
dotnet tool install --global Reeve.PluginDev --version 1.16.0
reeve-plugindev pack --project src/Reeve.Plugins.Nut/Reeve.Plugins.Nut.csproj \
    --manifest src/Reeve.Plugins.Nut/reeve-plugin.json --out pack-out --version 1.0.0 --unsigned
```

Reeve records such an install as Unsigned and asks for confirmation before installing it. A Reeve that requires
signatures (`Plugins:RequireSignature`) refuses it.
