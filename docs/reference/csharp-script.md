# C# Script internals

Permissions, the block's configuration, the globals a script sees and troubleshooting are in the
[plugin README](../../src/Reeve.Plugins.CSharpScript/README.md).

## A block-only plugin

The assembly has one registration, `CSharpScriptRegistration`, which lists the block factory, and no plugin factory.
`reeve-plugindev pack` therefore writes a `declared` section with no factory and one block: `CSharpScript`, privileged,
with dynamic ports, no static ports and the configuration fields `Code`, `InputPorts` and `OutputPorts`. Reeve
registers the block from that section and runs it in the pool the type is assigned to. The permissions and hosts the
operator grants are the manifest's, as for every type.

## One execution

1. `Code` must be a non-blank string, or the block throws an `ArgumentException`.
2. The block asks its host services for `IScriptHostServices`. The pool offers it only when the grant holds
   `workflows.script-host`; without it the block throws `CSharpScriptHostMissingException` before it compiles
   anything.
3. The source is compiled, or taken from the cache (below).
4. The script runs with a `CSharpScriptContext` whose `Input` is the node's inputs without `Code`, `InputPorts` and
   `OutputPorts`, whose `Output` is an empty dictionary, and whose `Logger`, `Host` and `CancellationToken` are the
   block context's logger, the script host and the node's token. The dictionary the script filled is the block's
   result.

The failures are coded exceptions (`IWorkflowCodedException`), so the pool reports them as `block_failed` of kind
`coded` and the node's `_error.code` is the code:

| Exception | Code |
|---|---|
| `CSharpScriptCompilationException` | `csharp-script-compilation-failed` |
| `CSharpScriptExecutionException` | `csharp-script-runtime-error` |
| `CSharpScriptHostMissingException` | `csharp-script-host-not-granted` |

An `OperationCanceledException` passes through unwrapped only while the node's token is cancelled, so a cancelled
run ends as a cancellation. Any other exception from the script, a cancellation the script raised itself while the
token was live included, becomes a `CSharpScriptExecutionException` that keeps the original as its inner exception.

## Compiling

The compiler builds a Roslyn script over `CSharpScriptContext` as its globals type, with the references and imports
of the SDK's `CSharpScriptEnvironment`, the one list the editor's cheat sheet is drawn from too. It collects the
compilation's errors and warnings, adds an error for every `#r` directive in any syntax tree (a file pulled in with
`#load` included), and refuses the script when there is an error. Otherwise it emits the assembly into memory. A
script with no code to run, a file of comments for example, emits nothing and runs as a no-op.

## Load contexts

Each emitted assembly is loaded into a collectible `ScriptLoadContext` of its own. The context resolves every
reference of the script, the SDK, `Reeve.Contracts`, `ReeveWorkflow.Abstractions`, `Microsoft.Extensions.Logging.Abstractions`
and the framework, by asking the load context the plugin itself was loaded into. That context hands out the
host-shared copies the backend passes to every plugin, so a `DeviceRef` in `Input` and the `IScriptHostServices`
behind `Host` are the types the script was compiled against, and the cast of the globals succeeds. A script context
that fell back to the process's default context would see other copies of those assemblies wherever the plugin's
context does not share the default one, and the script would fail to start with an `InvalidCastException`.

The compiler keeps only the submission's entry delegate, never the Roslyn `Compilation`. Once a script has left the
cache and no run holds its delegate, nothing references its load context and the runtime unloads it.

## Cache

`CSharpScriptCompiler.Shared` is a static of the plugin assembly, so every execution of the block in one load of the
type shares it, and an update of the plugin starts with an empty one. It maps the SHA-256 of the source to the
compiled delegate, holds at most 128 entries and evicts the least recently used. Two runs that compile the same new
source at once both compile it, and the first to finish is kept. A run that holds an evicted script finishes on it.

## Tests

| Contract | Test |
|---|---|
| A script runs over its inputs, sees no configuration keys, receives `DeviceRef`, `RoomRef` and `Guid` inputs, and reaches the script host with the values and token it gave | `CSharpScriptBlockTests` |
| Each failure carries its code, a missing script host fails before compiling, and a cancelled node ends as a cancellation | `CSharpScriptBlockTests` |
| `#r` is refused, also through `#load`; every example of the SDK environment compiles; the cache hits, evicts the least recently used and still runs an evicted script that a caller holds | `CSharpScriptCompilerTests` |
| A script run by the plugin loaded into a load context of its own, whose shared assemblies come from another context, uses that context's types | `PluginLoadContextTests` |
| Distinct scripts do not retain their compilations, and a recompiled script's assembly is unloaded once nothing runs it | `CSharpScriptCompilerRetentionTests` |
