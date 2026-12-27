# C# Script

Provides the `CSharpScript` workflow block, which compiles a node's C# code and runs it with the node's inputs, its
outputs and Reeve's script host. Reeve ships no script block of its own since 1.5.0. This plugin registers the block
under the id, display name, category and configuration of the one Reeve used to ship, so a workflow that holds a C#
Script node runs again once the plugin is installed. Only a Catch branch or error policy that tells the built-in
block's failures apart needs a look; see [Failures](#failures).

The plugin has no instances and no configuration: installing it adds the block to the workflow editor's palette.

## Requirements

- A Reeve host with Reeve SDK 1.14.1 support.
- C# scripting switched on (`Managed:Capabilities:CSharpScripting`, on by default). With it off, Reeve refuses the
  block's registration and the palette does not list it.
- A plugin pool to run the plugin in. Give it a pool of its own; see [Security](#security).

Reeve gives the block id `CSharpScript` only to a privileged block of the plugin type `csharp-script`, so no other
plugin can take it over.

## Installation

Install **C# Script** from the plugin marketplace in Reeve, where the official index lists it. The release artifact
is `ghcr.io/reeve-iot/reeve-common-plugins/csharp-script`. Grant `workflows.script-host` when asked, and assign the
type to its own pool under **Settings → Plugins → Pools**. There is no instance to add.

Installing or updating the plugin swaps the block in place, without a backend restart. A script compiled by the
previous version is compiled again by the new one on its next run.

## Permissions

| Permission | Why |
|---|---|
| `workflows.script-host` (required) | Gives a script the `Host` global. Every call on it acts as the workflow's owner, in the run's execution. Without it every run of the block fails with `csharp-script-host-not-granted`. |
| `http.outbound` to any host (`*`), optional | `Host.CreateHttpClient()` builds a client of this plugin's outbound egress. A script calls addresses its author chooses, so the plugin cannot name its hosts. Without the permission, scripts that do not make HTTP calls still run. |

What a script reaches over HTTP is decided by the operator's egress rules: the host list, the address check and the
pool's egress proxy, which guards every request. `ScriptHttpClientOptions.GuardEgress` has no effect in a pool, so
setting it to false does not open anything. A script that opens a raw socket is not checked by the egress rules at
all, as for any plugin; only the pool's network decides where it goes.

## Security

A script runs with the full rights of the pool process. It can read the pool's files and environment, open sockets,
and reach every other plugin loaded in the same pool, and nothing inside the process can stop it: sandboxing in a
process is not achievable. Treat the right to save a workflow with this block as deploy access to the pool.

- Assign `csharp-script` to a pool of its own, so a script shares its process with no other plugin.
- The block is privileged: Reeve lets only users trusted with privileged blocks save a workflow that holds it, and
  runs such a workflow only for them.
- Every `Host` call acts as the workflow's owner; a script cannot name another user.
- Never feed untrusted input, such as a webhook body or a device payload, into a script without validating it.

## The `CSharpScript` block

| Configuration | Type | Required | Meaning |
|---|---|---|---|
| `Code` | Code | yes | The C# script. |
| `InputPorts` | String | no | The node's input ports, as JSON: `[{"name":"Lamp","type":"Device"}]`. |
| `OutputPorts` | String | no | The node's output ports, in the same form. |

The block declares dynamic ports: each node lists its own inputs and outputs with their types. A script sees these
globals:

| Global | Type | Meaning |
|---|---|---|
| `Input` | `IReadOnlyDictionary<string, object?>` | The node's input values, keyed by port name. `Code`, `InputPorts` and `OutputPorts` are not in it. |
| `Output` | `IDictionary<string, object?>` | What the script assigns here becomes the node's outputs, keyed by port name. |
| `Logger` | `ILogger` | Writes to the backend log under the category `WorkflowBlock.csharp-script`. The lines carry no workflow execution or node property. |
| `CancellationToken` | `CancellationToken` | The node's token. Pass it to every awaited call so a cancelled or timed-out run stops the script. |
| `Host` | `IScriptHostServices` | The script host: devices, scenes, workflows, helpers, notifications, rooms and the home, all as the workflow's owner. |

The namespaces a script imports and the assemblies it may use are the ones `CSharpScriptEnvironment` of the Reeve SDK
lists, which the workflow editor's cheat sheet shows. `#r` is refused, also inside a file pulled in with `#load`.

Inputs arrive in the shape of their port type:

| Port type | Value in `Input` |
|---|---|
| `String`, `Number`, `Int`, `Boolean` | `string`, `double`, `long`, `bool` |
| `DateTime` | `DateTimeOffset` |
| `Device`, `Room` (a device subtype included) | `DeviceRef` (`Reeve.Contracts.Devices`) or `RoomRef` (`Reeve.Contracts.Household`) |
| `Scene` | `Guid` |
| `Collection<T>`, `Map<String,V>` | a `List` or a `Dictionary` of the element's value |
| any other type, and a port without a type | a scalar, or a `JsonElement` for an object or an array |

So a script unboxes an `Int` input as `(long)Input["Count"]`, and reads a device as
`var lamp = (DeviceRef)Input["Lamp"]!;` followed by `await Host.GetDeviceAsync(lamp.Id, CancellationToken);`.
The outputs `Host.TriggerWorkflowAsync` returns cross as JSON: a whole number arrives as a `long`, any other number as
a `double`, text, a date or an id as a `string`, and a list or an object as a `JsonElement`.

### Failures

| Code | When |
|---|---|
| `csharp-script-compilation-failed` | The code does not compile. The message gives the number of errors and the first one with its line and column. |
| `csharp-script-runtime-error` | The script threw. The message carries the exception's message. An `OperationCanceledException` the script raises itself while the node is still running counts as a runtime error. |
| `csharp-script-host-not-granted` | The plugin's grant lacks `workflows.script-host`. Nothing is compiled. |

A node whose `Code` is empty fails with `block-failed`. A node that is cancelled or times out ends as the engine
records a cancellation or a timeout, not with one of these codes. A `TaskCanceledException` the script raises itself
while the node is still running, such as an `HttpClient` timeout, is not wrapped: it fails the node with
`block-failed`, and the engine retries it when the node has a retry policy. The codes reach the run's `_error.code`,
so a Try/Catch or an error policy can tell them apart.

The block Reeve used to ship failed differently: every failure had the code `block-failed`, and a compile error or an
exception from the script arrived as `CSharpScriptCompilationException` or `CSharpScriptExecutionException`. The
plugin's failures arrive in a Catch branch as the pool's coded failure, with one of the codes above in
`_error.code`. A Catch branch or error policy that matched `block-failed` or one of those exception types for a C#
Script node must match the new codes instead.

### Compilation cache

A compiled script is kept by the hash of its source, at most 128 scripts per pool process, the least recently used
dropped first. The cache only saves compile time: a script that is not in it is compiled again on its next run. Each
compilation's code lives in a load context of its own that the runtime releases once nothing runs it, so a script
that is rarely run costs compile time, not memory. Editing a script compiles it again.

## Troubleshooting

| Symptom | Cause and fix |
|---|---|
| Every run fails with `csharp-script-host-not-granted` | Grant `workflows.script-host` on the plugin's permissions page. |
| `Host.CreateHttpClient()` fails | `http.outbound` is not granted. Grant it on the plugin's permissions page. |
| An HTTP call from a script is refused | The target is outside the egress rules: a refused address, or a host the operator's egress proxy blocks. Reeve's blocked-egress log names it. |
| `Specified cast is not valid` from `(int)Input["Count"]` | An `Int` input arrives as a `long`. Unbox it as `(long)Input["Count"]`. |
| A workflow that holds a C# Script node does not start, with `script-plugin-missing` | The plugin is not installed, or Reeve has not registered its block yet. Install it and assign its type to a pool. |
| The block is not in the palette | C# scripting is switched off on this Reeve (`Managed:Capabilities:CSharpScripting`). |

## How it works

See the [reference page](../../docs/reference/csharp-script.md).
