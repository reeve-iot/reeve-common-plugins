using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Devices;
using Reeve.PluginAbstractions;
using Reeve.PluginPackaging.Loading;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.CSharpScript.Tests;

[Collection(ProcessGcStateCollection.Name)]
public sealed class PluginLoadContextTests
{
    private const int CollectionAttempts = 20;

    private static readonly string PluginPath = Path.Combine(AppContext.BaseDirectory, "plugin-copy", "Reeve.Plugins.CSharpScript.dll");

    [Fact]
    public async Task A_script_run_by_the_plugin_in_its_own_load_context_uses_the_hosts_shared_types()
    {
        var context = PluginLoadContext.Open(PluginPath, "csharp-script-shared-types");
        try
        {
            var plugin = context.LoadPluginAssembly(PluginPath);
            plugin.Should().NotBeSameAs(typeof(CSharpScriptBlock).Assembly, "the plugin must run from its own load context");
            var host = Substitute.For<IScriptHostServices>();
            var device = new DeviceRef(Guid.NewGuid());

            var outputs = await Block(plugin).ExecuteAsync(new Dictionary<string, object?>
            {
                ["Code"] = """
                    Output["isDeviceRef"] = Input["Lamp"] is DeviceRef;
                    var lamp = (DeviceRef)Input["Lamp"]!;
                    await Host.SendNotificationAsync("Lamp", lamp.Id.ToString());
                    """,
                ["Lamp"] = device,
            }, Scripts.BlockContext(host), CancellationToken.None);

            outputs["isDeviceRef"].Should().Be(true);
            await host.Received(1).SendNotificationAsync("Lamp", device.Id.ToString(), null, null, Arg.Any<CancellationToken>());
        }
        finally
        {
            context.Retire();
        }
    }

    [Fact]
    public async Task The_plugins_load_context_unloads_after_the_plugin_ran_a_script()
    {
        var (outcome, unloaded) = await RunInRetiredContextAsync("Output[\"n\"] = (long)Input[\"n\"] + 1;");
        await Task.Yield();

        outcome.Should().Be("n=2");
        Collected(unloaded).Should().BeTrue("a retired plugin that compiled and ran a script must leave nothing that holds its load context");
    }

    [Fact]
    public async Task The_plugins_load_context_unloads_after_a_script_failed_to_compile()
    {
        var (outcome, unloaded) = await RunInRetiredContextAsync("this is not C#");
        await Task.Yield();

        outcome.Should().Be(CSharpScriptCompilationException.ErrorCode);
        Collected(unloaded).Should().BeTrue("a retired plugin whose script did not compile must leave nothing that holds its load context");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<(string Outcome, WeakReference Context)> RunInRetiredContextAsync(string code)
    {
        var context = PluginLoadContext.Open(PluginPath, "csharp-script-unload");
        var outcome = await RunAsync(context.LoadPluginAssembly(PluginPath), code);
        context.Retire();
        return (outcome, new WeakReference(context));
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task<string> RunAsync(Assembly plugin, string code)
    {
        try
        {
            var outputs = await Block(plugin).ExecuteAsync(
                new Dictionary<string, object?> { ["Code"] = code, ["n"] = 1L },
                Scripts.BlockContext(Substitute.For<IScriptHostServices>()),
                CancellationToken.None);
            return string.Join(",", outputs.Select(output => $"{output.Key}={output.Value}"));
        }
        catch (Exception exception) when (exception is IWorkflowCodedException coded)
        {
            return coded.Code;
        }
    }

    private static IWorkflowBlockPlugin Block(Assembly plugin) =>
        ((IWorkflowBlockRegistration)Activator.CreateInstance(
            plugin.GetType(typeof(CSharpScriptRegistration).FullName!, throwOnError: true)!)!)
        .GetWorkflowBlockFactories().Single().Create();

    private static bool Collected(WeakReference context)
    {
        for (var attempt = 0; attempt < CollectionAttempts && context.IsAlive; attempt++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }

        return !context.IsAlive;
    }
}
