using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.CSharpScript.Tests;

internal static class Scripts
{
    public static WorkflowBlockContext BlockContext(IScriptHostServices? host, bool hostServices = true) => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = new ThrowingServiceProvider(),
        HostServices = hostServices ? new FakeWorkflowHost(host) : null,
    };

    public static CSharpScriptContext ScriptContext(
        IDictionary<string, object?> output,
        IReadOnlyDictionary<string, object?>? input = null,
        CancellationToken cancellationToken = default) => new()
    {
        Input = input ?? new Dictionary<string, object?>(),
        Output = output,
        Logger = NullLogger.Instance,
        Host = Substitute.For<IScriptHostServices>(),
        CancellationToken = cancellationToken,
    };

    public static async Task<Dictionary<string, object?>> RunAsync(
        CSharpScriptCompiler compiler, string code, IReadOnlyDictionary<string, object?>? input = null)
    {
        var output = new Dictionary<string, object?>();
        var script = await compiler.CompileAsync(code, CancellationToken.None);
        await CSharpScriptCompiler.ExecuteAsync(script, ScriptContext(output, input), CancellationToken.None);
        return output;
    }
}

internal sealed class FakeWorkflowHost(IScriptHostServices? scriptHost) : IWorkflowHostServices
{
    public IReadOnlyCollection<string> GrantedPermissions { get; } =
        scriptHost is null ? [] : [PluginPermissions.WorkflowsScriptHost];

    public T? TryGet<T>() where T : class => typeof(T) == typeof(IScriptHostServices) ? (T?)scriptHost : null;
}

internal sealed class ThrowingServiceProvider : IServiceProvider
{
    public object? GetService(Type serviceType) =>
        throw new InvalidOperationException($"A plugin block reached the deny-all Services provider for '{serviceType}'.");
}
