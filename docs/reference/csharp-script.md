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

An `OperationCanceledException` passes through unwrapped while the node's token is cancelled, so a cancelled run
ends as a cancellation. A `TaskCanceledException` the script raises itself while the token is live, such as an
`HttpClient` timeout, passes through unwrapped too: the pool reports it as `block_failed` of kind `task_cancelled`,
Reeve raises it again as a `TaskCanceledException`, and the engine retries it under the node's retry policy, as it
does for any block. It carries no code of its own, so its `_error.code` is `block-failed`. Any other exception from
the script, an `OperationCanceledException` it raised itself while the token was live included, becomes a
`CSharpScriptExecutionException` that keeps the original as its inner exception.

## Compiling

The compiler builds a Roslyn script compilation (`CSharpCompilation.CreateScriptCompilation`) over
`CSharpScriptContext` as its globals type, with the references and imports of the SDK's `CSharpScriptEnvironment`,
the one list the editor's cheat sheet is drawn from too. The remaining references, the reference and source
resolvers and the compile options are those of Roslyn's default `ScriptOptions`, the framework's core library
included. It does not go through Roslyn's `Script` API: that API creates a load context per compile that never
unloads, and the context's type comes from the plugin's own copy of Roslyn, so the plugin could never be unloaded
again after its first compile. It collects the
compilation's errors and warnings, adds an error for every `#r` directive in any syntax tree (a file pulled in with
`#load` included), and refuses the script when there is an error. Otherwise it emits the assembly into memory. A
script with no code to run, a file of comments for example, emits nothing and runs as a no-op.

## Load contexts

Each emitted assembly is loaded into a plain collectible `AssemblyLoadContext` of its own, and the compiler calls the
submission's entry point through a delegate. The context resolves nothing itself, so every reference of the script
comes from the process's default context: the framework, and the SDK, `Reeve.Contracts`,
`ReeveWorkflow.Abstractions` and `Microsoft.Extensions.Logging.Abstractions`, which the SDK's `PluginLoadContext`
leaves to the default context for every plugin. These are the copies the plugin and the host use, so a `DeviceRef`
in `Input` and the `IScriptHostServices` behind `Host` are the types the script was compiled against, and the cast of
the globals succeeds.

The script context is a type of the runtime, not of the plugin. A context type defined in the plugin would tie every
script context to the plugin assembly, whose static cache holds the scripts' delegates, which hold their contexts:
the plugin's load context could then never be collected after an update or an uninstall.

The compiler keeps only the submission's entry delegate, never the Roslyn `Compilation`. Once a script has left the
cache and no run holds its delegate, nothing references its load context and the runtime unloads it. When the plugin
is updated or uninstalled, nothing outside its load context references it, so it unloads after its scripts.

## Cache

`CSharpScriptCompiler.Shared` is a static of the plugin assembly, so every execution of the block in one load of the
type shares it, and an update of the plugin starts with an empty one. It maps the SHA-256 of the source to the
compiled delegate, holds at most 128 entries and evicts the least recently used. Two runs that compile the same new
source at once both compile it, and the first to finish is kept. A run that holds an evicted script finishes on it.

## Tests

| Contract | Test |
|---|---|
| A script runs over its inputs, sees no configuration keys, receives `DeviceRef`, `RoomRef` and `Guid` inputs, and reaches the script host with the values and token it gave | `CSharpScriptBlockTests` |
| Each failure carries its code, a node without code and a missing script host fail before compiling, a cancelled node ends as a cancellation, a `TaskCanceledException` the script raises passes through unwrapped, and a node saved for the built-in block runs through the plugin's factory | `CSharpScriptBlockTests` |
| `#r` is refused, also through `#load`; every example of the SDK environment compiles; a script naming a REST contract type is refused with a diagnostic naming it, and the same script with the SDK record compiles; the cache hits, evicts the least recently used and still runs an evicted script that a caller holds | `CSharpScriptCompilerTests` |
| A script run by the plugin loaded into the SDK's `PluginLoadContext` uses the host's shared types, and the plugin's context is collected after it is retired, both once a script ran and once one failed to compile | `PluginLoadContextTests` |
| Distinct scripts do not retain their compilations, and a recompiled script's assembly is unloaded once nothing runs it | `CSharpScriptCompilerRetentionTests` |
