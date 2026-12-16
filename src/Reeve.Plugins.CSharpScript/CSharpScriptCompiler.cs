using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Scripting;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.CSharpScript;

internal sealed class CSharpScriptCompiler
{
    internal const int DefaultCapacity = 128;

    public static CSharpScriptCompiler Shared { get; } = new(DefaultCapacity);

    private static readonly ScriptOptions Options = ScriptOptions.Default
        .WithReferences(CSharpScriptEnvironment.ReferencedAssemblies)
        .WithImports(CSharpScriptEnvironment.Imports);

    private static readonly CSharpParseOptions ParseOptions = new(LanguageVersion.Latest, kind: SourceCodeKind.Script);

    private static readonly CSharpCompilationOptions CompilationOptions = new(
        OutputKind.DynamicallyLinkedLibrary,
        usings: Options.Imports,
        optimizationLevel: Options.OptimizationLevel,
        checkOverflow: Options.CheckOverflow,
        allowUnsafe: Options.AllowUnsafe,
        warningLevel: Options.WarningLevel,
        sourceReferenceResolver: Options.SourceResolver,
        metadataReferenceResolver: Options.MetadataResolver,
        assemblyIdentityComparer: DesktopAssemblyIdentityComparer.Default);

    private static readonly ImmutableArray<MetadataReference> References = CoreLibrary().AddRange(Options.MetadataReferences);

    private static readonly Func<object?[], Task<object>> NoCode = _ => Task.FromResult<object>(null!);

    private static readonly DiagnosticDescriptor ReferenceDirectiveRefused = new(
        "REEVESCRIPT001",
        "Assembly references are not supported",
        "#r is not supported: a script can use only the assemblies the scripting environment lists",
        "Scripting",
        DiagnosticSeverity.Error,
        isEnabledByDefault: true);

    private readonly int capacity;
    private readonly Lock cacheGate = new();
    private readonly Dictionary<string, LinkedListNode<CompiledScript>> cache = new(StringComparer.Ordinal);
    private readonly LinkedList<CompiledScript> recency = new();
    private int compileCount;

    internal CSharpScriptCompiler(int capacity)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(capacity);
        this.capacity = capacity;
    }

    internal int CompileCount => Volatile.Read(ref compileCount);

    public Task<CompiledScript> CompileAsync(string code, CancellationToken cancellationToken)
    {
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(code)));

        lock (cacheGate)
        {
            if (cache.TryGetValue(hash, out var node))
            {
                Touch(node);
                return Task.FromResult(node.Value);
            }
        }

        return Task.Run(() => Remember(Compile(code, hash, cancellationToken)), cancellationToken);
    }

    public static async Task ExecuteAsync(CompiledScript script, CSharpScriptContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            await script.Run([context, null]).ConfigureAwait(false);
        }
        catch (Exception ex) when (!PassesThrough(ex, cancellationToken))
        {
            throw new CSharpScriptExecutionException(ex);
        }
    }

    private static bool PassesThrough(Exception exception, CancellationToken cancellationToken) =>
        exception is TaskCanceledException
        || (exception is OperationCanceledException && cancellationToken.IsCancellationRequested);

    private CompiledScript Compile(string code, string hash, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref compileCount);
        var compilation = CSharpCompilation.CreateScriptCompilation(
            $"script-{hash}",
            CSharpSyntaxTree.ParseText(code, ParseOptions, cancellationToken: cancellationToken),
            References,
            CompilationOptions,
            returnType: typeof(object),
            globalsType: typeof(CSharpScriptContext));
        var diagnostics = RefusedReferenceDirectives(compilation, cancellationToken)
            .Concat(compilation.GetDiagnostics(cancellationToken)
                .Where(d => d.Severity is DiagnosticSeverity.Error or DiagnosticSeverity.Warning))
            .ToArray();

        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new CSharpScriptCompilationException(diagnostics);

        return Load(compilation, hash, cancellationToken);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026:RequiresUnreferencedCode",
        Justification = "The script assembly is emitted at run time against the untrimmed assemblies the plugin loads; the plugin is never trimmed.")]
    private static CompiledScript Load(Compilation compilation, string hash, CancellationToken cancellationToken)
    {
        using var image = new MemoryStream();
        var emit = compilation.Emit(image, cancellationToken: cancellationToken);
        if (emit.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            throw new CSharpScriptCompilationException(emit.Diagnostics);

        if (!emit.Success || compilation.GetEntryPoint(cancellationToken) is not { } entryPoint)
            return new CompiledScript(hash, NoCode);

        image.Position = 0;
        var loadContext = new AssemblyLoadContext($"script-{hash[..16]}", isCollectible: true);
        var assembly = loadContext.LoadFromStream(image);
        var run = ScriptEntryPoint.Bind(assembly, entryPoint.ContainingType.MetadataName, entryPoint.MetadataName);
        return new CompiledScript(hash, run);
    }

    private CompiledScript Remember(CompiledScript compiled)
    {
        lock (cacheGate)
        {
            if (cache.TryGetValue(compiled.Hash, out var existing))
            {
                Touch(existing);
                return existing.Value;
            }

            cache.Add(compiled.Hash, recency.AddFirst(compiled));
            if (cache.Count > capacity)
            {
                cache.Remove(recency.Last!.Value.Hash);
                recency.RemoveLast();
            }

            return compiled;
        }
    }

    private void Touch(LinkedListNode<CompiledScript> node)
    {
        recency.Remove(node);
        recency.AddFirst(node);
    }

    private static ImmutableArray<MetadataReference> CoreLibrary() =>
        [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)];

    private static IEnumerable<Diagnostic> RefusedReferenceDirectives(Compilation compilation, CancellationToken cancellationToken) =>
        compilation.SyntaxTrees
            .SelectMany(tree => tree.GetRoot(cancellationToken).DescendantNodes(descendIntoTrivia: true))
            .OfType<ReferenceDirectiveTriviaSyntax>()
            .Select(directive => Diagnostic.Create(ReferenceDirectiveRefused, directive.GetLocation()));
}

internal sealed record CompiledScript(string Hash, Func<object?[], Task<object>> Run);
