using System.Reflection;
using System.Runtime.Loader;
using AwesomeAssertions;
using Reeve.Contracts.Devices;

namespace Reeve.Plugins.CSharpScript.Tests;

public sealed class PluginLoadContextTests
{
    private static readonly string[] HostShared =
    [
        "Reeve.PluginAbstractions",
        "ReeveWorkflow.Abstractions",
        "Reeve.Contracts",
        "Reeve.Adapters.Protocol",
        "Microsoft.Extensions.Logging.Abstractions",
    ];

    [Fact]
    public async Task A_script_run_by_a_plugin_in_its_own_load_context_uses_the_hosts_copies_of_the_shared_assemblies()
    {
        var hostContext = new SharedHostContext();
        var pluginContext = new IsolatedPluginContext(hostContext);
        var plugin = pluginContext.LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "Reeve.Plugins.CSharpScript.dll"));
        var hostDeviceRef = hostContext.LoadFromAssemblyName(new AssemblyName("Reeve.Contracts")).GetType(typeof(DeviceRef).FullName!, throwOnError: true)!;
        hostDeviceRef.Should().NotBeSameAs(typeof(DeviceRef), "the host's shared assemblies must not be the test's own copies");

        var calls = new List<(string Method, object?[] Arguments)>();
        var scriptHost = Proxy(hostContext, "Reeve.PluginAbstractions", "Reeve.PluginAbstractions.IScriptHostServices", (method, args) =>
        {
            calls.Add((method.Name, args ?? []));
            return method.ReturnType == typeof(Task) ? Task.CompletedTask : null;
        });
        var hostServices = Proxy(hostContext, "ReeveWorkflow.Abstractions", "ReeveWorkflow.Abstractions.IWorkflowHostServices", (method, _) =>
            method.Name == "TryGet" && method.GetGenericArguments()[0].IsInstanceOfType(scriptHost) ? scriptHost : null);

        var deviceId = Guid.NewGuid();
        var device = Activator.CreateInstance(hostDeviceRef, deviceId)!;
        var inputs = new Dictionary<string, object?>
        {
            ["Code"] = """
                Output["isDeviceRef"] = Input["Lamp"] is DeviceRef;
                var lamp = (DeviceRef)Input["Lamp"]!;
                await Host.SendNotificationAsync("Lamp", lamp.Id.ToString());
                """,
            ["Lamp"] = device,
        };

        var outputs = await Execute(plugin, hostContext, hostServices, inputs);

        outputs["isDeviceRef"].Should().Be(true);
        calls.Should().ContainSingle(c => c.Method == "SendNotificationAsync")
            .Which.Arguments.Take(2).Should().Equal("Lamp", deviceId.ToString());
    }

    private static Task<IReadOnlyDictionary<string, object?>> Execute(
        Assembly plugin, SharedHostContext hostContext, object hostServices, IReadOnlyDictionary<string, object?> inputs)
    {
        var contextType = hostContext.LoadFromAssemblyName(new AssemblyName("ReeveWorkflow.Abstractions"))
            .GetType("ReeveWorkflow.Abstractions.WorkflowBlockContext", throwOnError: true)!;
        var nullLogger = hostContext.LoadFromAssemblyName(new AssemblyName("Microsoft.Extensions.Logging.Abstractions"))
            .GetType("Microsoft.Extensions.Logging.Abstractions.NullLogger", throwOnError: true)!
            .GetProperty("Instance")!.GetValue(null);
        var context = Activator.CreateInstance(contextType)!;
        contextType.GetProperty("ExecutionId")!.SetValue(context, Guid.NewGuid());
        contextType.GetProperty("UserId")!.SetValue(context, Guid.NewGuid());
        contextType.GetProperty("Logger")!.SetValue(context, nullLogger);
        contextType.GetProperty("Services")!.SetValue(context, new ThrowingServiceProvider());
        contextType.GetProperty("HostServices")!.SetValue(context, hostServices);

        var block = Activator.CreateInstance(plugin.GetType("Reeve.Plugins.CSharpScript.CSharpScriptBlock", throwOnError: true)!)!;
        return (Task<IReadOnlyDictionary<string, object?>>)block.GetType().GetMethod("ExecuteAsync")!
            .Invoke(block, [inputs, context, CancellationToken.None])!;
    }

    private static object Proxy(AssemblyLoadContext context, string assembly, string interfaceName, Func<MethodInfo, object?[]?, object?> handler)
    {
        var type = context.LoadFromAssemblyName(new AssemblyName(assembly)).GetType(interfaceName, throwOnError: true)!;
        var proxy = DispatchProxy.Create(type, typeof(HandlerProxy));
        ((HandlerProxy)proxy).Handler = handler;
        return proxy;
    }

    public class HandlerProxy : DispatchProxy
    {
        public Func<MethodInfo, object?[]?, object?> Handler { get; set; } = (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Handler(targetMethod!, args);
    }

    private sealed class SharedHostContext() : AssemblyLoadContext("test-host-shared")
    {
        protected override Assembly? Load(AssemblyName assemblyName) =>
            HostShared.Contains(assemblyName.Name) && File.Exists(PathOf(assemblyName))
                ? LoadFromAssemblyPath(PathOf(assemblyName))
                : null;
    }

    private sealed class IsolatedPluginContext(SharedHostContext host) : AssemblyLoadContext("test-plugin")
    {
        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (HostShared.Contains(assemblyName.Name))
                return host.LoadFromAssemblyName(assemblyName);
            return assemblyName.Name!.StartsWith("Microsoft.CodeAnalysis", StringComparison.Ordinal)
                ? LoadFromAssemblyPath(PathOf(assemblyName))
                : null;
        }
    }

    private static string PathOf(AssemblyName assemblyName) => Path.Combine(AppContext.BaseDirectory, assemblyName.Name + ".dll");
}
