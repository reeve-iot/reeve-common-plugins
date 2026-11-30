using System.Diagnostics.Metrics;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using Reeve.PluginAbstractions;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomePluginMeterLifecycleTests
{
    [Fact]
    public async Task Disposing_one_instance_keeps_the_other_instances_metrics_exporting()
    {
        var first = CreatePlugin(Guid.NewGuid());
        var secondInstanceId = Guid.NewGuid();
        var second = CreatePlugin(secondInstanceId);
        var exported = new List<Metric>();
        using var provider = Sdk.CreateMeterProviderBuilder()
            .AddMeter("Reeve.Plugins.ESPHome")
            .AddInMemoryExporter(exported)
            .Build();

        second.IncrementBleDecodeFailures();
        provider.ForceFlush();
        BleDecodeFailuresExportedFor(exported, secondInstanceId).Should().Be(1);
        exported.Clear();

        await first.DisposeAsync();
        second.IncrementBleDecodeFailures();
        provider.ForceFlush();

        BleDecodeFailuresExportedFor(exported, secondInstanceId).Should().Be(2);

        exported.Clear();
        second.IncrementBleDecodeFailures();
        provider.ForceFlush();
        BleDecodeFailuresExportedFor(exported, secondInstanceId).Should().Be(3);

        await second.DisposeAsync();
    }

    private static long BleDecodeFailuresExportedFor(IEnumerable<Metric> exported, Guid instanceId)
    {
        var metrics = exported
            .Where(m => m.Name == "reeve_esphome_ble_decode_failures_total")
            .Where(m => m.MeterTags?.Any(t => t.Key == "instance_id" && Equals(t.Value, instanceId.ToString())) == true)
            .ToList();
        metrics.Should().NotBeEmpty();
        var sum = 0L;
        foreach (var metric in metrics)
        foreach (var point in metric.GetMetricPoints())
            sum += point.GetSumLong();
        return sum;
    }

    private static ESPHomePlugin CreatePlugin(Guid instanceId)
    {
        var hostServices = Substitute.For<IPluginHostServices>();
        TestStorage.AttachInMemory(hostServices);
        hostServices.Logger.Returns(NullLogger.Instance);
        return new ESPHomePlugin(instanceId, new Dictionary<string, string> { ["MdnsEnabled"] = "false" }, hostServices);
    }
}
