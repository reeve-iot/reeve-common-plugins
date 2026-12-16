using Microsoft.CodeAnalysis;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.CSharpScript;

public abstract class CSharpScriptException : Exception, IWorkflowCodedException
{
    private protected CSharpScriptException(string message, Exception? innerException = null)
        : base(message, innerException)
    {
    }

    public abstract string Code { get; }
}

public sealed class CSharpScriptCompilationException : CSharpScriptException
{
    public const string ErrorCode = "csharp-script-compilation-failed";

    internal CSharpScriptCompilationException(IReadOnlyList<Diagnostic> diagnostics)
        : base(Describe(diagnostics))
    {
        Diagnostics = diagnostics;
    }

    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    public override string Code => ErrorCode;

    private static string Describe(IReadOnlyList<Diagnostic> diagnostics)
    {
        var errors = diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
        return $"Script compilation failed with {errors.Length} errors. First error: {errors.FirstOrDefault()}";
    }
}

public sealed class CSharpScriptExecutionException : CSharpScriptException
{
    public const string ErrorCode = "csharp-script-runtime-error";

    internal CSharpScriptExecutionException(Exception innerException)
        : base($"Error executing C# script: {innerException.Message}", innerException)
    {
    }

    public override string Code => ErrorCode;
}

public sealed class CSharpScriptHostMissingException : CSharpScriptException
{
    public const string ErrorCode = "csharp-script-host-not-granted";

    internal CSharpScriptHostMissingException()
        : base($"The C# Script block has no script host: grant the plugin 'csharp-script' the permission '{PluginPermissions.WorkflowsScriptHost}' on its permissions page.")
    {
    }

    public override string Code => ErrorCode;
}
