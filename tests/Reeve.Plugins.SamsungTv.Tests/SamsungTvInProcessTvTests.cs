using Reeve.Plugins.SamsungTv.Scenarios;
using Xunit;

namespace Reeve.Plugins.SamsungTv.Tests;

public sealed class SamsungTvPairingFlowTests(InProcessTv tv) : SamsungTvPairingScenarios(tv), IClassFixture<InProcessTv>;

public sealed class SamsungTvPluginTests(InProcessTv tv) : SamsungTvPluginScenarios(tv), IClassFixture<InProcessTv>;

public sealed class SamsungTvPowerTests(InProcessTv tv) : SamsungTvPowerScenarios(tv), IClassFixture<InProcessTv>;

public sealed class SamsungTvReplicaTests(InProcessTv tv) : SamsungTvReplicaScenarios(tv), IClassFixture<InProcessTv>;

public sealed class SamsungTvIdentityTests(InProcessTv tv) : SamsungTvIdentityScenarios(tv), IClassFixture<InProcessTv>;
