using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using NSubstitute;
using Reeve.PluginAbstractions;
using Reeve.PluginAbstractions.Configuration;

namespace Reeve.Plugins.Ntfy.Tests;

public sealed class NtfyConfigFlowTests
{
    private readonly NtfyPluginFactory factory = new();
    private readonly FakeNtfyServer server = new();

    private static Dictionary<string, object?> Answers(params (string Key, object? Value)[] overrides)
    {
        var answers = new Dictionary<string, object?>
        {
            [NtfySettings.ServerUrlKey] = "http://ntfy.test",
            [NtfySettings.TopicKey] = "reeve_home",
            [NtfySettings.AccessTokenKey] = Config.Token,
            [NtfySettings.UsernameKey] = "",
            [NtfySettings.PasswordKey] = null,
            [NtfySettings.ForwardSystemAlertsKey] = true,
        };
        foreach (var (key, value) in overrides)
            answers[key] = value;
        return answers;
    }

    private static Dictionary<string, object?> EditForm(params (string Key, object? Value)[] typed)
    {
        var answers = new NtfyPluginFactory().StartStep!.Fields!.ToDictionary(
            f => f.Name, f => f.Type == PluginConfigFieldType.Boolean ? (object?)(f.DefaultValue == "true") : f.DefaultValue ?? "");
        foreach (var (key, value) in typed)
            answers[key] = value;
        return answers;
    }

    private ConfigFlowContext EditContext(IReadOnlyDictionary<string, string> existing)
    {
        var prior = existing.ToDictionary(
            kv => kv.Key,
            kv => (object?)(kv.Key is NtfySettings.AccessTokenKey or NtfySettings.PasswordKey ? "***REDACTED***" : kv.Value));
        var context = Context();
        return new ConfigFlowContext
        {
            FlowId = context.FlowId,
            UserId = context.UserId,
            PluginTypeId = context.PluginTypeId,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>> { ["__options_flow_prior__"] = prior },
            HostServices = context.HostServices,
        };
    }

    private async Task<Dictionary<string, string>> Created(params (string Key, object? Value)[] overrides)
    {
        var existing = Stored(await Submit(Answers(overrides)));
        server.Requests.Clear();
        return existing;
    }

    private ConfigFlowContext Context()
    {
        var host = Substitute.For<IPluginHostServices>();
        host.TryGet<IHttpEgress>().Returns(new FakeEgress(server));
        return new ConfigFlowContext
        {
            FlowId = "flow",
            UserId = Guid.NewGuid(),
            PluginTypeId = NtfyPluginFactory.TypeId,
            PriorStepAnswers = new Dictionary<string, IReadOnlyDictionary<string, object?>>(),
            HostServices = host,
        };
    }

    private Task<ConfigFlowResult> Submit(IReadOnlyDictionary<string, object?> answers, ConfigFlowContext? context = null) =>
        factory.SubmitAsync(
            factory.StartStep!.Id,
            answers.ToDictionary(kv => kv.Key, kv => (object?)JsonSerializer.SerializeToElement(kv.Value)),
            context ?? Context(),
            CancellationToken.None);

    private static Dictionary<string, string> Stored(ConfigFlowResult result, IReadOnlyDictionary<string, string>? existing = null)
    {
        var merged = new Dictionary<string, string>(existing ?? new Dictionary<string, string>());
        foreach (var (key, value) in result.Should().BeOfType<ConfigFlowResult.Finish>().Subject.FinalConfig)
            merged[key] = value?.ToString() ?? string.Empty;
        return merged.ToDictionary(kv => kv.Key, kv => kv.Value.Trim());
    }

    [Theory]
    [InlineData("secret ")]
    [InlineData(" secret")]
    public async Task A_password_the_host_would_store_differently_is_refused_before_the_probe(string password)
    {
        var answers = Answers((NtfySettings.AccessTokenKey, ""), (NtfySettings.UsernameKey, "svc"), (NtfySettings.PasswordKey, password));

        var result = await Submit(answers);

        result.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("password").And.NotContain("secret");
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task The_probe_authenticates_with_exactly_what_the_plugin_later_reads()
    {
        var answers = Answers((NtfySettings.AccessTokenKey, ""), (NtfySettings.UsernameKey, " svc "), (NtfySettings.PasswordKey, "pw"));

        var result = await Submit(answers);

        NtfySettings.TryParse(Stored(result), out var stored, out _).Should().BeTrue();
        server.Single.Authorization.Should().Be(stored!.Authorization!.ToString());
    }

    [Fact]
    public async Task Saving_publishes_one_quiet_message_with_the_credential_and_finishes()
    {
        var result = await Submit(Answers());

        var probe = server.Single;
        probe.Text("topic").Should().Be("reeve_home");
        probe.Int("priority").Should().Be(1);
        probe.Authorization.Should().Be($"Bearer {Config.Token}");
        NtfySettings.TryParse(Stored(result), out var settings, out _).Should().BeTrue();
        settings!.Topic.Should().Be("reeve_home");
        NtfySettings.ForwardsSystemAlerts(Stored(result).GetValueOrDefault(NtfySettings.ForwardSystemAlertsKey)).Should().BeTrue();
    }

    [Fact]
    public async Task Blank_optional_fields_store_a_config_the_plugin_accepts()
    {
        var answers = Answers((NtfySettings.ServerUrlKey, null), (NtfySettings.AccessTokenKey, ""), (NtfySettings.ForwardSystemAlertsKey, false));

        var result = await Submit(answers);

        NtfySettings.TryParse(Stored(result), out var settings, out _).Should().BeTrue();
        settings!.ServerUri.Should().Be(new Uri(NtfySettings.DefaultServerUrl));
        settings.Authorization.Should().BeNull();
        NtfySettings.ForwardsSystemAlerts(Stored(result)[NtfySettings.ForwardSystemAlertsKey]).Should().BeFalse();
    }

    [Fact]
    public async Task Editing_from_a_token_to_a_password_leaves_no_stale_token_behind()
    {
        var existing = await Created();
        var edit = EditForm((NtfySettings.UsernameKey, "svc"), (NtfySettings.PasswordKey, "pw"));

        var afterEdit = Stored(await Submit(edit, EditContext(existing)), existing);

        NtfySettings.TryParse(afterEdit, out var settings, out var error).Should().BeTrue(error);
        settings!.Authorization!.ToString().Should().Be(server.Single.Authorization);
        settings.Authorization!.Scheme.Should().Be("Basic");
    }

    [Fact]
    public async Task Editing_from_a_password_to_a_token_leaves_no_stale_password_behind()
    {
        var existing = await Created((NtfySettings.AccessTokenKey, ""), (NtfySettings.UsernameKey, "svc"), (NtfySettings.PasswordKey, "pw"));

        var afterEdit = Stored(await Submit(EditForm((NtfySettings.AccessTokenKey, Config.Token)), EditContext(existing)), existing);

        NtfySettings.TryParse(afterEdit, out var settings, out var error).Should().BeTrue(error);
        settings!.Authorization!.ToString().Should().Be($"Bearer {Config.Token}");
    }

    [Fact]
    public async Task A_new_token_on_an_edit_is_tested_against_the_stored_server_not_the_default()
    {
        var existing = await Created();

        var afterEdit = Stored(await Submit(EditForm((NtfySettings.AccessTokenKey, "tk_rotatedtokenvalue0000000000002")), EditContext(existing)), existing);

        var probe = server.Single;
        probe.Uri.Should().Be(new Uri("http://ntfy.test/"));
        probe.Authorization.Should().Be("Bearer tk_rotatedtokenvalue0000000000002");
        probe.Text("topic").Should().Be("reeve_home");
        NtfySettings.TryParse(afterEdit, out var settings, out _).Should().BeTrue();
        settings!.ServerUri.Should().Be(new Uri("http://ntfy.test"));
    }

    [Fact]
    public async Task A_new_password_on_an_edit_is_tested_with_the_stored_username()
    {
        var existing = await Created((NtfySettings.AccessTokenKey, ""), (NtfySettings.UsernameKey, "svc"), (NtfySettings.PasswordKey, "old"));

        var afterEdit = Stored(await Submit(EditForm((NtfySettings.PasswordKey, "new")), EditContext(existing)), existing);

        NtfySettings.TryParse(afterEdit, out var settings, out _).Should().BeTrue();
        server.Single.Authorization.Should().Be(settings!.Authorization!.ToString());
        afterEdit[NtfySettings.UsernameKey].Should().Be("svc");
    }

    [Fact]
    public async Task An_edit_that_leaves_every_field_blank_keeps_the_instance_and_sends_nothing()
    {
        var existing = await Created((NtfySettings.ServerUrlKey, "http://ntfy.lan"), (NtfySettings.TopicKey, "garage"));

        var afterEdit = Stored(await Submit(EditForm(), EditContext(existing)), existing);

        server.Requests.Should().BeEmpty();
        afterEdit.Should().Equal(existing);
    }

    [Fact]
    public async Task An_edit_changing_only_the_topic_keeps_the_credential_unseen_and_sends_nothing()
    {
        var existing = await Created();

        var afterEdit = Stored(await Submit(EditForm((NtfySettings.TopicKey, "garage")), EditContext(existing)), existing);

        server.Requests.Should().BeEmpty();
        NtfySettings.TryParse(afterEdit, out var settings, out _).Should().BeTrue();
        settings!.Topic.Should().Be("garage");
        settings.Authorization!.ToString().Should().Be($"Bearer {Config.Token}");
    }

    [Theory]
    [InlineData(NtfySettings.TopicKey, "bad topic")]
    [InlineData(NtfySettings.ServerUrlKey, "ftp://ntfy.lan")]
    public async Task An_invalid_edit_keeps_the_operator_on_the_form(string key, string value)
    {
        var existing = await Created();

        var result = await Submit(EditForm((key, value)), EditContext(existing));

        result.Should().BeOfType<ConfigFlowResult.Retry>();
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_new_username_on_an_edit_needs_the_password_with_it()
    {
        var existing = await Created((NtfySettings.AccessTokenKey, ""), (NtfySettings.UsernameKey, "svc"), (NtfySettings.PasswordKey, "pw"));

        var result = await Submit(EditForm((NtfySettings.UsernameKey, "other")), EditContext(existing));

        result.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("password");
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Unticking_forward_on_an_edit_switches_alerts_off()
    {
        var existing = await Created();

        var afterEdit = Stored(await Submit(EditForm((NtfySettings.ForwardSystemAlertsKey, false)), EditContext(existing)), existing);

        NtfySettings.ForwardsSystemAlerts(afterEdit[NtfySettings.ForwardSystemAlertsKey]).Should().BeFalse();
    }

    [Fact]
    public async Task Moving_to_another_server_without_a_new_credential_leaves_the_saved_one_behind()
    {
        var existing = await Created();

        var afterEdit = Stored(await Submit(EditForm((NtfySettings.ServerUrlKey, "https://ntfy.sh")), EditContext(existing)), existing);

        var probe = server.Single;
        probe.Uri.Should().Be(new Uri("https://ntfy.sh/"));
        probe.Authorization.Should().BeNull();
        NtfySettings.TryParse(afterEdit, out var settings, out _).Should().BeTrue();
        settings!.Authorization.Should().BeNull();
    }

    [Fact]
    public async Task Retyping_the_saved_server_keeps_the_credential_and_sends_nothing()
    {
        var existing = await Created();

        var afterEdit = Stored(await Submit(EditForm((NtfySettings.ServerUrlKey, "http://NTFY.test/")), EditContext(existing)), existing);

        server.Requests.Should().BeEmpty();
        NtfySettings.TryParse(afterEdit, out var settings, out _).Should().BeTrue();
        settings!.Authorization!.ToString().Should().Be($"Bearer {Config.Token}");
    }

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    public async Task The_forward_flag_is_stored_as_the_plain_edit_form_reads_it(bool ticked, string stored)
    {
        var result = await Submit(Answers((NtfySettings.ForwardSystemAlertsKey, ticked)));

        Stored(result)[NtfySettings.ForwardSystemAlertsKey].Should().Be(stored);
    }

    [Fact]
    public async Task A_new_instance_needs_a_topic()
    {
        var result = await Submit(Answers((NtfySettings.TopicKey, "")));

        result.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("Topic");
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Invalid_answers_keep_the_operator_on_the_form_without_publishing()
    {
        var result = await Submit(Answers((NtfySettings.TopicKey, "no spaces allowed")));

        result.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("Topic");
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_token_with_a_line_break_is_refused_on_the_form()
    {
        var result = await Submit(Answers((NtfySettings.AccessTokenKey, "tk_abc\ndef")));

        result.Should().BeOfType<ConfigFlowResult.Retry>();
        server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task A_refused_test_message_keeps_the_operator_on_the_form_with_the_reason()
    {
        server.Answer(HttpStatusCode.Forbidden, """{"code":40301,"http":403,"error":"forbidden"}""");

        var result = await Submit(Answers());

        result.Should().BeOfType<ConfigFlowResult.Retry>().Which.Message.Should().Contain("403").And.NotContain(Config.Token);
    }

    [Fact]
    public async Task An_unknown_step_fails_the_flow()
    {
        var result = await factory.SubmitAsync("step-nope", Answers(), Context(), CancellationToken.None);

        result.Should().BeOfType<ConfigFlowResult.Error>().Which.Message.Should().Contain("step-nope");
        server.Requests.Should().BeEmpty();
    }
}
