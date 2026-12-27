# Fixtures

Each file holds the description and the replies of one real Meross device, taken from a recorded trace in the
`emulator_traces` folder of [krahabb/meross_lan](https://github.com/krahabb/meross_lan) (MIT, see
`tools/third-party-notices/licenses/meross_lan.txt`). `source` names the trace. `all` and `ability` are the device's
answers to `Appliance.System.All` and `Appliance.System.Ability`, `replies` the last recorded answer to a `GET` of each
namespace, `recordedGets` the `GET` payloads the device was asked with, and `recordedSets` the `SET` payloads it
acknowledged in the trace. Identifiers and addresses are
replaced with placeholders.
