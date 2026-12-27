# CLAUDE.md

This file guides Claude Code and contributors working in this repository. [README.md](README.md) introduces the
plugins, [CONTRIBUTING.md](CONTRIBUTING.md) covers building, testing, writing and adding a plugin, and releasing, and
[docs/](docs/README.md) holds the architecture, operations and reference pages.

## What this repository is

A monorepo of Reeve's lightweight in-process plugins: .NET assemblies that the Reeve backend loads into its own
process, with no sidecar workload. Each plugin is a signed OCI artifact of its own; a release tag publishes every
plugin or a single one. The platform lives in [reeve-iot/reeve](https://github.com/reeve-iot/reeve). This repository
compiles only against the published Reeve packages, never against the backend source tree.

## Build and test

```bash
dotnet build ReeveCommonPlugins.slnx -c Release
dotnet test ReeveCommonPlugins.slnx -c Release --filter "FullyQualifiedName!~IntegrationTests"
```

The `*.IntegrationTests.Docker` suites need Docker. CI tests the plugins a change touches; a change of the SDK version in
`Directory.Packages.props` tests all of them, so a breaking SDK change fails all. See
[Which tests run](CONTRIBUTING.md#which-tests-run).

## Packages and releases

`Directory.Packages.props` pins one Reeve SDK version for every plugin through Central Package Management. Canonical
tokens are constants inlined into the plugin assembly, so when a Reeve release changes one, move the pin and release
the affected plugins; a stale pin ships a literal the host no longer accepts and the plugin silently stops ingesting.
The pin and every manifest's `minSdkVersion` move together; the release fails its floor check when a build's
`minSdkVersion` differs from the committed one.

Tags and the release workflow are described in [CONTRIBUTING.md](CONTRIBUTING.md#releasing).

## Rules to read before changing code

[docs/architecture/plugin-conventions.md](docs/architecture/plugin-conventions.md) holds what every plugin must get
right: permissions and hosts, multiple replicas, load contexts, state, packaging. Several of these fail quietly, so
read it before you add or change a plugin. Adding a plugin follows
[CONTRIBUTING.md](CONTRIBUTING.md#adding-a-plugin). Some upstream projects are references only and no code may be
copied from them; see [Third-party code](CONTRIBUTING.md#third-party-code).

## Engineering principles

Refuse rare cases instead of building mechanisms for them. The code does not have to survive every misuse: whoever
sets out to break an installation will manage it, and what matters is that the damage is noticed early and named in
plain words. Before adding a fallback, recovery path, retry, second check, compatibility shim or tolerant reader, ask
how often the case really occurs. If it is extremely rare, or only hand-crafted input reaches it, detect it, refuse it
with a clear error that says what the operator can do, and document the refusal. Stopping is a valid outcome; the
system does not have to recover from everything. When the choice is between a cheap detection with a refusal and heavy
machinery or a hopeful rescue, choose the refusal.

Source code carries no comments. Do not add any, including the explanatory comments a generated change tends to
carry: names, types and tests carry the meaning, and the documentation carries what code cannot show. The exceptions
are tool and compiler directives, doc comments on the public API of published packages, and licence headers of
vendored files.

When review finds a serious defect, fix its cause and every other place that relies on the same assumption, not only
the line that showed it. When a plan disagrees with the code, the code wins. Never claim a build or a test passed
without the output that shows it; if you could not run something, say so.

## Tests

A test proves behaviour, never a value: assert what the code does, not that a constant holds its literal or that a
file contains a line. Never write a test that reads source or project files and matches a pattern. No fixed sleeps and
no wall-clock assertions; use fake time or an awaited signal. Integration tests use real dependencies in containers.
Tests use xUnit v3 and AwesomeAssertions; the suites that need Docker or real devices are described in
[CONTRIBUTING.md](CONTRIBUTING.md#testing).

## Documentation

Update the documentation a change affects in the same pull request. Describe the system as it is now, without
history. Use no internal hostnames, private addresses, home paths or credentials, in docs or anywhere else in a diff.
Do not commit plans, task lists, notes or scratch files.

## Pull requests

Open a pull request against `main` when the branch is finished and its tests pass. Use Conventional Commits and push
follow-up commits rather than force-pushing during review. Leave the Claude Code session link out of pull request
descriptions, comments and reviews, and end a description written by Claude with:

`🤖 Generated with [Claude Code](https://claude.com/claude-code)`
