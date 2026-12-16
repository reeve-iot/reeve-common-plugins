using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;

namespace Reeve.Plugins.CSharpScript.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessGcStateCollection
{
    public const string Name = "Process GC state";
}

[Collection(ProcessGcStateCollection.Name)]
public sealed class CSharpScriptCompilerRetentionTests(ITestOutputHelper output)
{
    private const int DistinctScripts = 30;

    private const long BudgetBytesPerScript = 512 * 1024;

    private const int Recompiles = 20;

    [Fact]
    public async Task Compiling_distinct_scripts_does_not_retain_their_compilations()
    {
        var compiler = new CSharpScriptCompiler(CSharpScriptCompiler.DefaultCapacity);
        await compiler.CompileAsync("var warmUp = 1;", CancellationToken.None);

        var baseline = LiveBytes();
        await CompileDistinctAsync(compiler);
        var growth = LiveBytes() - baseline;

        var perScript = growth / (double)DistinctScripts;
        output.WriteLine($"{DistinctScripts} scripts retained {growth / 1048576.0:F1} MB, {perScript / 1048576.0:F2} MB each");

        perScript.Should().BeLessThan(
            BudgetBytesPerScript,
            "a cached script must not keep its Roslyn Compilation alive: {0} distinct scripts retained {1:F1} MB, "
            + "{2:F2} MB each, which is the shape of caching the Script instead of its runner",
            DistinctScripts,
            growth / 1048576.0,
            perScript / 1048576.0);
        GC.KeepAlive(compiler);
    }

    [Fact]
    public async Task Recompiling_a_script_whose_cache_entry_is_gone_does_not_accumulate_assemblies()
    {
        var marker = "Probe" + Guid.NewGuid().ToString("N");
        var code = $"class {marker} {{ }} Output[\"n\"] = (int)Input[\"n\"] + 1;";

        await RecompileInFreshCachesAsync(code);
        var loaded = LoadedAssembliesDeclaring(marker);
        output.WriteLine($"{Recompiles} recompiles left {loaded} assemblies loaded");

        loaded.Should().BeLessThan(
            Recompiles / 2,
            "a recompiled script's assembly must be released once nothing runs it: {0} recompiles of one source left "
            + "{1} copies loaded, the shape of loading every compilation into a context that never unloads",
            Recompiles,
            loaded);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task RecompileInFreshCachesAsync(string code)
    {
        for (var i = 0; i < Recompiles; i++)
        {
            var compiler = new CSharpScriptCompiler(CSharpScriptCompiler.DefaultCapacity);
            var result = await Scripts.RunAsync(compiler, code, new Dictionary<string, object?> { ["n"] = i });
            result["n"].Should().Be(i + 1, "each recompiled copy must still run");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task CompileDistinctAsync(CSharpScriptCompiler compiler)
    {
        for (var i = 0; i < DistinctScripts; i++)
            await compiler.CompileAsync($"var distinct = {i};", CancellationToken.None);
    }

    private static int LoadedAssembliesDeclaring(string marker)
    {
        for (var pass = 0; pass < 10; pass++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true);
            GC.WaitForPendingFinalizers();
        }

        return AppDomain.CurrentDomain.GetAssemblies().Count(a => !a.IsDynamic && Declares(a, marker));
    }

    private static bool Declares(Assembly assembly, string typeName)
    {
        try
        {
            return assembly.GetTypes().Any(t => t.Name == typeName);
        }
        catch (ReflectionTypeLoadException ex)
        {
            return ex.Types.Any(t => t?.Name == typeName);
        }
    }

    private static long LiveBytes()
    {
        for (var pass = 0; pass < 3; pass++)
        {
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
        }

        return GC.GetTotalMemory(forceFullCollection: true);
    }
}
