using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Actions;
using Reeve.PluginAbstractions.Configuration;
using Xunit;

namespace Reeve.Plugins.ESPHome.Tests;

public sealed class ESPHomeBindkeyActionFlowTests
{
    private const string Mac = "A4:C1:38:00:00:01";
    private const string BindkeyHex = "00112233445566778899aabbccddeeff";

    private static InstanceActionContext Context()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.AuditSink.Returns(Substitute.For<IPluginAuditSink>());
        return new InstanceActionContext
        {
            FlowId = "flow-1",
            UserId = Guid.NewGuid(),
            PluginInstanceId = Guid.NewGuid(),
            ActionId = "set-bindkey",
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = host,
        };
    }

    [Fact]
    public async Task Submit_ValidMacAndKey_RoutesThroughStore_KeyReadableWithoutRestart()
    {
        var store = new ObjectStorageBindkeyStore(storage: null, NullLogger.Instance);
        var flow = new ESPHomeSetBindkeyActionFlow(store);

        var result = await flow.SubmitAsync(
            ESPHomeSetBindkeyActionFlow.StepForm,
            new Dictionary<string, object?> { [ESPHomeSetBindkeyActionFlow.FieldMac] = Mac, [ESPHomeSetBindkeyActionFlow.FieldBindkey] = BindkeyHex },
            Context(),
            default);

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        store.GetBindkey(Mac).Should().Equal(Convert.FromHexString(BindkeyHex));
    }

    [Fact]
    public async Task Submit_Finish_DoesNotEchoTheBindkey()
    {
        var store = new ObjectStorageBindkeyStore(storage: null, NullLogger.Instance);
        var flow = new ESPHomeSetBindkeyActionFlow(store);

        var result = (ConfigFlowResult.Finish)await flow.SubmitAsync(
            ESPHomeSetBindkeyActionFlow.StepForm,
            new Dictionary<string, object?> { [ESPHomeSetBindkeyActionFlow.FieldMac] = Mac, [ESPHomeSetBindkeyActionFlow.FieldBindkey] = BindkeyHex },
            Context(),
            default);

        string.Join("|", result.FinalConfig.Values.Select(v => v?.ToString())).Should().NotContain(BindkeyHex);
    }

    [Theory]
    [InlineData("A4-C1-38-00-00-01")]
    [InlineData("A4:C1:38:00:00")]
    [InlineData("not-a-mac")]
    public async Task Submit_RejectsNonCanonicalMac(string badMac)
    {
        var store = new ObjectStorageBindkeyStore(storage: null, NullLogger.Instance);
        var flow = new ESPHomeSetBindkeyActionFlow(store);

        var result = await flow.SubmitAsync(
            ESPHomeSetBindkeyActionFlow.StepForm,
            new Dictionary<string, object?> { [ESPHomeSetBindkeyActionFlow.FieldMac] = badMac, [ESPHomeSetBindkeyActionFlow.FieldBindkey] = BindkeyHex },
            Context(),
            default);

        result.Should().BeOfType<ConfigFlowResult.Retry>();
        store.GetBindkey("A4:C1:38:00:00:01").Should().BeNull();
    }

    [Theory]
    [InlineData("9a25a146b7722868cc9fcf6f924750")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    public async Task Submit_RejectsInvalidBindkey(string badKey)
    {
        var store = new ObjectStorageBindkeyStore(storage: null, NullLogger.Instance);
        var flow = new ESPHomeSetBindkeyActionFlow(store);

        var result = await flow.SubmitAsync(
            ESPHomeSetBindkeyActionFlow.StepForm,
            new Dictionary<string, object?> { [ESPHomeSetBindkeyActionFlow.FieldMac] = Mac, [ESPHomeSetBindkeyActionFlow.FieldBindkey] = badKey },
            Context(),
            default);

        result.Should().BeOfType<ConfigFlowResult.Retry>();
    }

    [Fact]
    public async Task RemoveFlow_ClearsStoredKey()
    {
        var store = new ObjectStorageBindkeyStore(storage: null, NullLogger.Instance);
        await store.SetBindkeyAsync(Mac, Convert.FromHexString(BindkeyHex), default);
        var flow = new ESPHomeRemoveBindkeyActionFlow(store);

        var result = await flow.SubmitAsync(
            ESPHomeRemoveBindkeyActionFlow.StepForm,
            new Dictionary<string, object?> { [ESPHomeRemoveBindkeyActionFlow.FieldMac] = Mac },
            Context(),
            default);

        result.Should().BeOfType<ConfigFlowResult.Finish>();
        store.GetBindkey(Mac).Should().BeNull();
    }
}
