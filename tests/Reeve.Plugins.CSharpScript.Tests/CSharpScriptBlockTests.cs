using AwesomeAssertions;
using NSubstitute;
using Reeve.Contracts.Devices;
using Reeve.Contracts.Household;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.CSharpScript.Tests;

public sealed class CSharpScriptBlockTests
{
    private readonly CSharpScriptCompiler compiler = new(CSharpScriptCompiler.DefaultCapacity);
    private readonly IScriptHostServices host = Substitute.For<IScriptHostServices>();

    private Task<IReadOnlyDictionary<string, object?>> Run(
        Dictionary<string, object?> inputs, WorkflowBlockContext? context = null, CancellationToken cancellationToken = default) =>
        new CSharpScriptBlock(compiler).ExecuteAsync(inputs, context ?? Scripts.BlockContext(host), cancellationToken);

    [Fact]
    public async Task Runs_the_script_over_its_inputs_and_returns_what_it_wrote_to_Output()
    {
        var outputs = await Run(new()
        {
            ["Code"] = "Output[\"result\"] = (int)Input[\"a\"] + (int)Input[\"b\"];",
            ["a"] = 1,
            ["b"] = 2,
        });

        outputs.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, object?>("result", 3));
    }

    [Fact]
    public async Task The_script_sees_neither_its_code_nor_its_port_lists_among_its_inputs()
    {
        var outputs = await Run(new()
        {
            ["Code"] = "Output[\"names\"] = string.Join(\",\", Input.Keys);",
            ["InputPorts"] = "[{\"name\":\"a\",\"type\":\"Int\"}]",
            ["OutputPorts"] = "[{\"name\":\"names\",\"type\":\"String\"}]",
            ["a"] = 1,
        });

        outputs["names"].Should().Be("a");
    }

    [Fact]
    public async Task Device_room_and_scene_inputs_arrive_as_DeviceRef_RoomRef_and_Guid()
    {
        var device = new DeviceRef(Guid.NewGuid());
        var room = new RoomRef(Guid.NewGuid());
        var scene = Guid.NewGuid();
        using var cts = new CancellationTokenSource();

        var outputs = await Run(new()
        {
            ["Code"] = """
                var lamp = (DeviceRef)Input["Lamp"]!;
                var room = Input["Room"] as RoomRef;
                await Host.GetDeviceAsync(lamp.Id, CancellationToken);
                await Host.ActivateSceneAsync((Guid)Input["Scene"]!, CancellationToken);
                Output["device"] = lamp;
                Output["room"] = room?.Id;
                """,
            ["Lamp"] = device,
            ["Room"] = room,
            ["Scene"] = scene,
        }, cancellationToken: cts.Token);

        outputs["device"].Should().Be(device);
        outputs["room"].Should().Be(room.Id);
        await host.Received(1).GetDeviceAsync(device.Id, cts.Token);
        await host.Received(1).ActivateSceneAsync(scene, cts.Token);
    }

    [Fact]
    public async Task A_script_calling_the_host_reaches_the_granted_script_host_with_the_values_it_gave()
    {
        var owner = Guid.NewGuid();
        var helper = Guid.NewGuid();
        host.OwnerUserId.Returns(owner);
        using var cts = new CancellationTokenSource();

        var outputs = await Run(new()
        {
            ["Code"] = """
                var helper = (Guid)Input["Helper"]!;
                await Host.SetHelperValueAsync(helper, "42", CancellationToken);
                await Host.IncrementHelperAsync(helper, -3, CancellationToken);
                await Host.SendNotificationAsync("Leak", "Water under the sink", "warning");
                Output["owner"] = Host.OwnerUserId;
                """,
            ["Helper"] = helper,
        }, cancellationToken: cts.Token);

        outputs["owner"].Should().Be(owner);
        await host.Received(1).SetHelperValueAsync(helper, "42", cts.Token);
        await host.Received(1).IncrementHelperAsync(helper, -3, cts.Token);
        await host.Received(1).SendNotificationAsync("Leak", "Water under the sink", "warning", null, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Without_the_script_host_the_block_fails_with_its_own_code_naming_the_grant_and_compiles_nothing()
    {
        var context = Scripts.BlockContext(host: null);

        var failure = await FluentActions.Awaiting(() => Run(new() { ["Code"] = "Output[\"a\"] = 1;" }, context))
            .Should().ThrowAsync<CSharpScriptHostMissingException>();

        failure.Which.Message.Should().Contain(PluginPermissions.WorkflowsScriptHost);
        failure.Which.Should().BeAssignableTo<IWorkflowCodedException>()
            .Which.Code.Should().Be(CSharpScriptHostMissingException.ErrorCode);
        compiler.CompileCount.Should().Be(0);
    }

    [Fact]
    public async Task A_context_without_host_services_fails_the_same_way()
    {
        var context = Scripts.BlockContext(host, hostServices: false);

        await FluentActions.Awaiting(() => Run(new() { ["Code"] = "Output[\"a\"] = 1;" }, context))
            .Should().ThrowAsync<CSharpScriptHostMissingException>();
    }

    [Fact]
    public async Task A_script_that_does_not_compile_fails_with_the_compilation_code_and_the_first_error_with_its_line()
    {
        var failure = await FluentActions.Awaiting(() => Run(new() { ["Code"] = "var a = 1;\nInvalid C# Code" }))
            .Should().ThrowAsync<CSharpScriptCompilationException>();

        failure.Which.Code.Should().Be(CSharpScriptCompilationException.ErrorCode);
        failure.Which.Message.Should().Contain("(2,");
    }

    [Fact]
    public async Task A_script_that_throws_fails_with_the_runtime_code_and_keeps_its_exception()
    {
        var failure = await FluentActions.Awaiting(() => Run(new() { ["Code"] = "throw new System.InvalidOperationException(\"Boom\");" }))
            .Should().ThrowAsync<CSharpScriptExecutionException>();

        failure.Which.Code.Should().Be(CSharpScriptExecutionException.ErrorCode);
        failure.Which.Code.Should().NotBe(CSharpScriptCompilationException.ErrorCode);
        failure.Which.InnerException.Should().BeOfType<InvalidOperationException>().Which.Message.Should().Be("Boom");
        failure.Which.Message.Should().Contain("Boom");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_node_without_code_is_refused(string? code)
    {
        await FluentActions.Awaiting(() => Run(new() { ["Code"] = code }))
            .Should().ThrowAsync<ArgumentException>().WithMessage("Code is required and must be a non-empty string.");
    }

    [Fact]
    public async Task A_run_whose_token_is_already_cancelled_ends_as_cancelled_and_not_as_a_script_failure()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var failure = await FluentActions.Awaiting(() => Run(new() { ["Code"] = "Output[\"a\"] = 1;" }, cancellationToken: cts.Token))
            .Should().ThrowAsync<OperationCanceledException>();

        failure.Which.Should().NotBeAssignableTo<IWorkflowCodedException>();
    }

    [Fact]
    public async Task Cancelling_the_node_stops_a_running_script_that_honours_its_token()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        host.SendNotificationAsync("started", Arg.Any<string>(), Arg.Any<string?>(), Arg.Any<Guid?>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                started.TrySetResult();
                return Task.CompletedTask;
            });
        using var cts = new CancellationTokenSource();

        var run = Run(new()
        {
            ["Code"] = """
                await Host.SendNotificationAsync("started", "waiting");
                await Task.Delay(Timeout.Infinite, CancellationToken);
                Output["finished"] = true;
                """,
        }, cancellationToken: cts.Token);
        await started.Task;
        await cts.CancelAsync();

        var failure = await FluentActions.Awaiting(() => run).Should().ThrowAsync<OperationCanceledException>();
        failure.Which.Should().NotBeAssignableTo<IWorkflowCodedException>();
    }

    [Fact]
    public async Task A_cancellation_the_script_raises_itself_while_the_node_is_live_is_a_script_failure()
    {
        await FluentActions.Awaiting(() => Run(new() { ["Code"] = "throw new TaskCanceledException(\"HTTP timeout\");" }))
            .Should().ThrowAsync<CSharpScriptExecutionException>()
            .Where(e => e.InnerException is TaskCanceledException);
    }

    [Fact]
    public void A_node_saved_for_the_built_in_block_fits_the_plugins_block()
    {
        var factory = new CSharpScriptRegistration().GetWorkflowBlockFactories().Should().ContainSingle().Subject;

        factory.BlockTypeId.Should().Be("CSharpScript");
        factory.DisplayName.Should().Be("C# Script");
        factory.Category.Should().Be("Scripting");
        factory.HasDynamicPorts.Should().BeTrue();
        factory.IsPrivileged.Should().BeTrue();
        factory.IsIdempotent.Should().BeFalse();
        factory.Inputs.Should().BeEmpty();
        factory.Outputs.Should().BeEmpty();
        factory.ConfigurationSchema.Should().HaveCount(3);
        factory.ConfigurationSchema.Should().ContainSingle(c => c.Name == "Code" && c.Required && c.Type == ConfigFieldType.Code);
        factory.ConfigurationSchema.Should().ContainSingle(c => c.Name == "InputPorts" && !c.Required && c.Type == ConfigFieldType.String);
        factory.ConfigurationSchema.Should().ContainSingle(c => c.Name == "OutputPorts" && !c.Required && c.Type == ConfigFieldType.String);
        factory.Create().Should().BeOfType<CSharpScriptBlock>();
    }
}
