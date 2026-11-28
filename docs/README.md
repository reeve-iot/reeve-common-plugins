# Documentation

| You want to | Read |
|---|---|
| Install, configure, upgrade or troubleshoot a plugin | [Operations](operations/README.md), the [configuration reference](operations/configuration.md) and the [FAQ](faq.md) |
| Build, test or release the plugins, or add one | [CONTRIBUTING.md](../CONTRIBUTING.md), then [architecture](architecture/README.md) |
| Understand how one plugin works inside | Its page under [reference](reference/README.md) |

## Contents

- [architecture/](architecture/README.md): how the plugins are built, and what every plugin must get right.
  [Plugin conventions](architecture/plugin-conventions.md), [MQTT plugins](architecture/mqtt-plugins.md),
  [notification plugins](architecture/notifications.md).
- [operations/](operations/README.md): the operator guide, with the [configuration reference](operations/configuration.md).
- [reference/](reference/README.md): one page per plugin.
- [faq.md](faq.md): known problems and common questions.

Each plugin also has a README next to its source in `src/Reeve.Plugins.<Name>/`, with its configuration fields,
constraints and troubleshooting.
