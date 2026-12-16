using System.Reflection;
using System.Runtime.Loader;

namespace Reeve.Plugins.CSharpScript;

internal sealed class ScriptLoadContext(string name, AssemblyLoadContext plugin) : AssemblyLoadContext(name, isCollectible: true)
{
    protected override Assembly? Load(AssemblyName assemblyName) => plugin.LoadFromAssemblyName(assemblyName);
}
