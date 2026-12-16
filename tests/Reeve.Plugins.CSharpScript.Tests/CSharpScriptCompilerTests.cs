using AwesomeAssertions;
using Microsoft.CodeAnalysis;
using Reeve.PluginAbstractions;

namespace Reeve.Plugins.CSharpScript.Tests;

public sealed class CSharpScriptCompilerTests
{
    private readonly CSharpScriptCompiler compiler = new(CSharpScriptCompiler.DefaultCapacity);

    [Fact]
    public async Task Invalid_code_is_refused_with_its_error_diagnostics()
    {
        var failure = await FluentActions.Awaiting(() => compiler.CompileAsync("This is not C# code;", CancellationToken.None))
            .Should().ThrowAsync<CSharpScriptCompilationException>();

        failure.Which.Diagnostics.Should().Contain(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public async Task A_comment_only_script_compiles_and_runs_as_a_no_op()
    {
        var output = await Scripts.RunAsync(compiler, "// nothing to do yet");

        output.Should().BeEmpty();
    }

    [Fact]
    public async Task The_same_source_is_compiled_once()
    {
        await compiler.CompileAsync("var x = 1;", CancellationToken.None);
        await compiler.CompileAsync("var x = 1;", CancellationToken.None);

        compiler.CompileCount.Should().Be(1);
    }

    [Fact]
    public async Task An_edited_script_compiles_again_and_each_version_runs_its_own_code()
    {
        var first = await Scripts.RunAsync(compiler, "Output[\"v\"] = 1;");
        var second = await Scripts.RunAsync(compiler, "Output[\"v\"] = 2;");

        compiler.CompileCount.Should().Be(2);
        first["v"].Should().Be(1);
        second["v"].Should().Be(2);
    }

    [Fact]
    public async Task At_capacity_the_least_recently_used_script_is_evicted()
    {
        var small = new CSharpScriptCompiler(3);
        for (var i = 0; i < 3; i++)
            await small.CompileAsync($"Output[\"v\"] = {i};", CancellationToken.None);
        for (var i = 0; i < 3; i++)
            await small.CompileAsync($"Output[\"v\"] = {i};", CancellationToken.None);
        small.CompileCount.Should().Be(3);

        await small.CompileAsync("Output[\"v\"] = 0;", CancellationToken.None);
        await small.CompileAsync("Output[\"v\"] = 3;", CancellationToken.None);
        var afterInsert = small.CompileCount;

        await small.CompileAsync("Output[\"v\"] = 0;", CancellationToken.None);
        small.CompileCount.Should().Be(afterInsert, "the script used just before the insert stays cached");
        await small.CompileAsync("Output[\"v\"] = 1;", CancellationToken.None);
        small.CompileCount.Should().Be(afterInsert + 1, "the least recently used script was evicted");
    }

    [Fact]
    public async Task Every_compiled_script_runs_whatever_the_full_cache_kept()
    {
        var small = new CSharpScriptCompiler(4);
        var compiled = new List<CompiledScript>();
        for (var i = 0; i < 12; i++)
            compiled.Add(await small.CompileAsync($"Output[\"i\"] = {i};", CancellationToken.None));

        for (var i = 0; i < compiled.Count; i++)
        {
            var output = new Dictionary<string, object?>();
            await CSharpScriptCompiler.ExecuteAsync(compiled[i], Scripts.ScriptContext(output), CancellationToken.None);
            output["i"].Should().Be(i);
        }
    }

    [Fact]
    public async Task An_evicted_script_still_runs_while_its_caller_holds_it()
    {
        var single = new CSharpScriptCompiler(1);
        var held = await single.CompileAsync(
            "Output[\"matched\"] = System.Text.RegularExpressions.Regex.IsMatch(\"abc\", \"b\");", CancellationToken.None);
        await single.CompileAsync("Output[\"other\"] = true;", CancellationToken.None);

        var output = new Dictionary<string, object?>();
        await CSharpScriptCompiler.ExecuteAsync(held, Scripts.ScriptContext(output), CancellationToken.None);

        output["matched"].Should().Be(true);
    }

    [Fact]
    public async Task A_reference_directive_is_refused_even_to_a_loadable_file_and_the_error_points_at_it()
    {
        var file = typeof(CSharpScriptCompilerTests).Assembly.Location;

        var failure = await FluentActions.Awaiting(() => compiler.CompileAsync($"#r \"{file}\"\nOutput[\"a\"] = 1;", CancellationToken.None))
            .Should().ThrowAsync<CSharpScriptCompilationException>();

        failure.Which.Diagnostics.Should().Contain(d => d.Severity == DiagnosticSeverity.Error
            && d.Location.GetLineSpan().StartLinePosition.Line == 0);
    }

    [Fact]
    public async Task A_reference_directive_arriving_through_a_loaded_script_file_is_refused()
    {
        var loaded = Path.Combine(Path.GetTempPath(), $"reeve-script-{Guid.NewGuid():N}.csx");
        await File.WriteAllTextAsync(loaded, $"#r \"{typeof(CSharpScriptCompilerTests).Assembly.Location}\"\n");
        try
        {
            await FluentActions.Awaiting(() => compiler.CompileAsync($"#load \"{loaded}\"\nOutput[\"a\"] = 1;", CancellationToken.None))
                .Should().ThrowAsync<CSharpScriptCompilationException>();
        }
        finally
        {
            File.Delete(loaded);
        }
    }

    [Fact]
    public async Task Every_global_example_of_the_SDK_environment_compiles()
    {
        foreach (var global in CSharpScriptEnvironment.Globals.Where(g => g.Example is not null))
            await FluentActions.Awaiting(() => compiler.CompileAsync(global.Example!, CancellationToken.None))
                .Should().NotThrowAsync($"the cheat-sheet example of {global.Name} is what an author copies");
    }

    [Fact]
    public async Task A_script_uses_the_host_the_contracts_and_LINQ_through_the_environments_references_and_imports()
    {
        const string code = """
            var devices = await Host.ListDevicesAsync(CancellationToken);
            DeviceSummary? first = devices.FirstOrDefault();
            await Host.ActivateSceneAsync((System.Guid)Input["Scene"], CancellationToken);
            Output["count"] = devices.Count;
            """;

        await FluentActions.Awaiting(() => compiler.CompileAsync(code, CancellationToken.None)).Should().NotThrowAsync();
    }

    public static TheoryData<string, string> ScriptsNamingRestTypes() => new()
    {
        { "TypedDeviceSummaryResponse", "TypedDeviceSummaryResponse first = (await Host.ListDevicesAsync()).First();" },
        { "TypedDeviceDetailResponse", "TypedDeviceDetailResponse detail = await Host.GetDeviceAsync(System.Guid.NewGuid());" },
        { "DeviceHistoryQuery", "var history = await Host.GetDeviceHistoryAsync(System.Guid.NewGuid(), new DeviceHistoryQuery());" },
        { "SceneSummaryResponse", "SceneSummaryResponse scene = (await Host.GetScenesAsync()).First();" },
    };

    public static TheoryData<string, string> ScriptsNamingSdkRecords() => new()
    {
        { "DeviceSummary", "DeviceSummary first = (await Host.ListDevicesAsync()).First();" },
        { "DeviceDetail", "DeviceDetail detail = await Host.GetDeviceAsync(System.Guid.NewGuid());" },
        { "DeviceHistoryFilter", "var history = await Host.GetDeviceHistoryAsync(System.Guid.NewGuid(), new DeviceHistoryFilter());" },
        { "SceneSummary", "SceneSummary scene = (await Host.GetScenesAsync()).First();" },
    };

    [Theory]
    [MemberData(nameof(ScriptsNamingRestTypes))]
    public async Task A_script_naming_a_rest_contract_type_is_refused_with_a_diagnostic_that_names_the_type(string typeName, string code)
    {
        var failure = await FluentActions.Awaiting(() => compiler.CompileAsync(code, CancellationToken.None))
            .Should().ThrowAsync<CSharpScriptCompilationException>();

        var errors = failure.Which.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        errors.Should().Contain(d => d.Id == "CS0246");
        errors.Should().Contain(d => d.GetMessage().Contains(typeName));
    }

    [Theory]
    [MemberData(nameof(ScriptsNamingSdkRecords))]
    public async Task The_same_script_written_with_the_sdk_record_compiles(string typeName, string code)
    {
        await FluentActions.Awaiting(() => compiler.CompileAsync(code, CancellationToken.None))
            .Should().NotThrowAsync(typeName);
    }

    [Fact]
    public async Task A_cancelled_compile_ends_as_cancelled()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await FluentActions.Awaiting(() => compiler.CompileAsync("Output[\"a\"] = 1;", cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();
    }
}
