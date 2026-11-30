using System.Net;
using AwesomeAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Reeve.PluginAbstractions;
using ReeveWorkflow.Abstractions;

namespace Reeve.Plugins.Ntfy.Tests;

public sealed class NtfyPublishBlockTests
{
    private readonly Guid instanceId = Guid.NewGuid();
    private readonly FakeNtfyServer server = new();

    private WorkflowBlockContext Context(IReadOnlyDictionary<string, string>? config = null, bool settings = true, bool egress = true) => new()
    {
        ExecutionId = Guid.NewGuid(),
        UserId = Guid.NewGuid(),
        Logger = NullLogger.Instance,
        Services = new ThrowingServiceProvider(),
        HostServices = new FakeHost(
            settings ? new FakeSettings(new Dictionary<Guid, IReadOnlyDictionary<string, string>> { [instanceId] = config ?? Config.Valid() }) : null,
            egress ? new FakeEgress(server) : null),
    };

    private Dictionary<string, object?> Inputs(params (string Key, object? Value)[] extra)
    {
        var inputs = new Dictionary<string, object?> { ["InstanceId"] = instanceId.ToString(), ["Message"] = "Garage door open" };
        foreach (var (key, value) in extra)
            inputs[key] = value;
        return inputs;
    }

    private Task<IReadOnlyDictionary<string, object?>> Run(Dictionary<string, object?> inputs, WorkflowBlockContext? context = null) =>
        new NtfyPublishBlockFactory().Create().ExecuteAsync(inputs, context ?? Context(), CancellationToken.None);

    [Fact]
    public async Task Publishes_through_the_configured_instance_and_returns_ntfys_message_id()
    {
        server.Answer(HttpStatusCode.OK, """{"id":"abc123","event":"message"}""");

        var result = await Run(Inputs(
            ("Title", "Garage"), ("Priority", "high"), ("Tags", "warning, door ,"), ("ClickUrl", "https://reeve.test/garage")));

        result["Success"].Should().Be(true);
        result["Error"].Should().Be(string.Empty);
        result["MessageId"].Should().Be("abc123");

        var request = server.Single;
        request.Uri.Should().Be(new Uri("http://ntfy.test/"));
        request.Authorization.Should().Be($"Bearer {Config.Token}");
        request.Text("topic").Should().Be("reeve_home");
        request.Text("message").Should().Be("Garage door open");
        request.Text("title").Should().Be("Garage");
        request.Int("priority").Should().Be(4);
        request.Tags.Should().Equal("warning", "door");
        request.Text("click").Should().Be("https://reeve.test/garage");
    }

    [Theory]
    [InlineData("3", 3)]
    [InlineData("urgent", 5)]
    [InlineData("MIN", 1)]
    [InlineData(" High ", 4)]
    public async Task Accepts_a_priority_as_text_or_an_ntfy_name(object priority, int expected)
    {
        await Run(Inputs(("Priority", priority)));

        server.Single.Int("priority").Should().Be(expected);
    }

    [Fact]
    public async Task A_topic_input_overrides_the_instances_topic()
    {
        await Run(Inputs(("Topic", "reeve_garage")));

        server.Single.Text("topic").Should().Be("reeve_garage");
    }

    [Theory]
    [InlineData("InstanceId", "not-a-guid")]
    [InlineData("Message", "   ")]
    [InlineData("Priority", "6")]
    [InlineData("Priority", 2.5)]
    [InlineData("Priority", 5L)]
    [InlineData("Tags", 7L)]
    [InlineData("Message", 42L)]
    [InlineData("Title", true)]
    [InlineData("Priority", "loud")]
    [InlineData("Topic", "bad topic")]
    [InlineData("ClickUrl", "not a url")]
    [InlineData("ClickUrl", "/dashboard")]
    [InlineData("ClickUrl", "javascript:alert(1)")]
    public async Task An_invalid_input_fails_the_block_without_publishing(string input, object value)
    {
        var result = await Run(Inputs((input, value)));

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain(input);
        result["MessageId"].Should().Be(string.Empty);
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refusal_is_reported_on_the_error_output()
    {
        server.Answer(HttpStatusCode.TooManyRequests, """{"code":42901,"http":429,"error":"limit reached: too many requests"}""");

        var result = await Run(Inputs());

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain("429").And.Contain("rate-limiting");
    }

    [Fact]
    public async Task An_id_that_is_not_an_ntfy_instance_fails_the_block()
    {
        var foreign = Guid.NewGuid();

        var result = await Run(Inputs(("InstanceId", foreign.ToString())));

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain(foreign.ToString()).And.Contain("not the id of an ntfy");
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task An_ntfy_instance_with_a_broken_config_fails_the_block()
    {
        var result = await Run(Inputs(), Context(config: Config.Valid((NtfySettings.TopicKey, "bad topic"))));

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain("not configured correctly");
        server.Requests.Should().BeEmpty();
    }

    [Theory]
    [InlineData(false, true, "settings")]
    [InlineData(true, false, "http.outbound")]
    public async Task A_missing_grant_fails_the_block_naming_the_permission(bool settings, bool egress, string permission)
    {
        var result = await Run(Inputs(), Context(settings: settings, egress: egress));

        result["Success"].Should().Be(false);
        ((string?)result["Error"]).Should().Contain(permission);
    }

    [Theory]
    [InlineData(HttpStatusCode.OK, """{"id":"abc123","event":"message"}""", true)]
    [InlineData(HttpStatusCode.OK, """{"event":"message"}""", true)]
    [InlineData(HttpStatusCode.TooManyRequests, """{"code":42901,"http":429,"error":"limit reached"}""", false)]
    [InlineData(HttpStatusCode.Forbidden, "", false)]
    public async Task Every_output_is_a_value_of_its_declared_port_on_success_and_on_failure(
        HttpStatusCode status, string body, bool success)
    {
        server.Answer(status, body);

        var result = await Run(Inputs());

        result["Success"].Should().Be(success);
        ShouldMatchDeclaredOutputs(result);
    }

    [Fact]
    public async Task A_block_refused_before_publishing_still_returns_a_value_on_every_output()
    {
        var result = await Run(Inputs(("Priority", "loud")));

        ShouldMatchDeclaredOutputs(result);
    }

    private static void ShouldMatchDeclaredOutputs(IReadOnlyDictionary<string, object?> result)
    {
        var outputs = new NtfyPublishBlockFactory().Outputs;
        result.Keys.Should().BeEquivalentTo(outputs.Select(p => p.Name));
        foreach (var port in outputs)
            result[port.Name].Should().BeOfType(ClrTypeOf(port.Type), $"output '{port.Name}' is declared {port.Type.Name}");
    }

    private static Type ClrTypeOf(PortValueType type) =>
        type == PortValueType.String ? typeof(string)
        : type == PortValueType.Boolean ? typeof(bool)
        : throw new NotSupportedException(type.Name);

    [Fact]
    public void The_registration_exposes_the_factory_and_the_block()
    {
        var registration = new NtfyPluginRegistration();

        registration.GetPluginFactories().Should().ContainSingle(f => f.PluginTypeId == NtfyPluginFactory.TypeId);
        registration.GetWorkflowBlockFactories().Should().ContainSingle(b => b.BlockTypeId == NtfyPublishBlockFactory.TypeId);
    }

    [Fact]
    public void Every_declared_input_has_a_config_field_so_the_block_works_unwired()
    {
        var factory = new NtfyPublishBlockFactory();

        factory.ConfigurationSchema.Select(f => f.Name).Should().BeEquivalentTo(factory.Inputs.Select(p => p.Name));
    }

    private sealed class FakeHost(ISettingsStoreAccess? settings, IHttpEgress? egress) : IWorkflowHostServices
    {
        public IReadOnlyCollection<string> GrantedPermissions { get; } = [PluginPermissions.Settings, PluginPermissions.HttpOutbound];

        public T? TryGet<T>() where T : class =>
            typeof(T) == typeof(ISettingsStoreAccess) ? (T?)settings
            : typeof(T) == typeof(IHttpEgress) ? (T?)egress
            : null;
    }

    private sealed class ThrowingServiceProvider : IServiceProvider
    {
        public object? GetService(Type serviceType) =>
            throw new InvalidOperationException($"A plugin block reached the deny-all Services provider for '{serviceType}'.");
    }
}
