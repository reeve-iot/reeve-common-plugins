using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace Reeve.Plugins.CSharpScript;

internal static class ScriptEntryPoint
{
    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "The type is the script class Roslyn just emitted into the assembly; nothing trims it.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075:DynamicallyAccessedMembers",
        Justification = "The method is the submission factory Roslyn just emitted; nothing trims it.")]
    public static Func<object?[], Task<object>> Bind(Assembly assembly, string typeName, string methodName) =>
        assembly.GetType(typeName, throwOnError: true)!
            .GetMethod(methodName, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .CreateDelegate<Func<object?[], Task<object>>>();
}
