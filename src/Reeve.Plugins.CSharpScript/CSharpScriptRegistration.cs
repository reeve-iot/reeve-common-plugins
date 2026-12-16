using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.CSharpScript;

public sealed class CSharpScriptRegistration : IWorkflowBlockRegistration
{
    public IReadOnlyCollection<IWorkflowBlockFactory> GetWorkflowBlockFactories() => [new CSharpScriptBlockFactory()];
}
