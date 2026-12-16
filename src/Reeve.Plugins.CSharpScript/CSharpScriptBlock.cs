using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.CSharpScript;

public sealed class CSharpScriptBlock : IWorkflowBlockPlugin
{
    internal const string CodeKey = "Code";
    internal const string InputPortsKey = "InputPorts";
    internal const string OutputPortsKey = "OutputPorts";

    private readonly CSharpScriptCompiler compiler;

    public CSharpScriptBlock() : this(CSharpScriptCompiler.Shared)
    {
    }

    internal CSharpScriptBlock(CSharpScriptCompiler compiler) => this.compiler = compiler;

    public async Task<IReadOnlyDictionary<string, object?>> ExecuteAsync(
        IReadOnlyDictionary<string, object?> inputs, WorkflowBlockContext context, CancellationToken cancellationToken)
    {
        if (inputs.GetValueOrDefault(CodeKey) is not string code || string.IsNullOrWhiteSpace(code))
            throw new ArgumentException("Code is required and must be a non-empty string.");

        var host = context.HostServices?.TryGet<IScriptHostServices>() ?? throw new CSharpScriptHostMissingException();

        var script = await compiler.CompileAsync(code, cancellationToken).ConfigureAwait(false);

        var outputs = new Dictionary<string, object?>();
        var scriptContext = new CSharpScriptContext
        {
            Input = inputs
                .Where(kv => kv.Key is not (CodeKey or InputPortsKey or OutputPortsKey))
                .ToDictionary(kv => kv.Key, kv => kv.Value),
            Output = outputs,
            Logger = context.Logger,
            Host = host,
            CancellationToken = cancellationToken,
        };

        await CSharpScriptCompiler.ExecuteAsync(script, scriptContext, cancellationToken).ConfigureAwait(false);

        return outputs;
    }
}

public sealed class CSharpScriptBlockFactory : IWorkflowBlockFactory
{
    public const string TypeId = "CSharpScript";

    public string BlockTypeId => TypeId;
    public string DisplayName => "C# Script";
    public string Description => "Executes custom C# code with dynamic inputs and outputs.";
    public string Category => "Scripting";
    public bool IsIdempotent => false;

    public bool HasDynamicPorts => true;

    public bool IsPrivileged => true;

    public IReadOnlyCollection<BlockPortDefinition> Inputs => [];

    public IReadOnlyCollection<BlockPortDefinition> Outputs => [];

    public IReadOnlyCollection<BlockConfigFieldDefinition> ConfigurationSchema =>
    [
        new(CSharpScriptBlock.CodeKey, "C# Code", ConfigFieldType.Code, Required: true,
            Description: "The C# script to execute. Use Input[] to read inputs and Output[] to write outputs."),
        new(CSharpScriptBlock.InputPortsKey, "Input Ports", ConfigFieldType.String, Required: false),
        new(CSharpScriptBlock.OutputPortsKey, "Output Ports", ConfigFieldType.String, Required: false),
    ];

    public IWorkflowBlockPlugin Create() => new CSharpScriptBlock();
}
