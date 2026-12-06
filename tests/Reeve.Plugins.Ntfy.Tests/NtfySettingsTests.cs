using AwesomeAssertions;

namespace Reeve.Plugins.Ntfy.Tests;

public sealed class NtfySettingsTests
{
    private static (NtfySettings? Settings, string? Error) Parse(Dictionary<string, string> config)
    {
        _ = NtfySettings.TryParse(config, out var settings, out var error);
        return (settings, error);
    }

    [Fact]
    public void A_blank_server_url_falls_back_to_ntfy_sh()
    {
        var (settings, _) = Parse(Config.Valid((NtfySettings.ServerUrlKey, "  ")));

        settings!.PublishUri.Should().Be(new Uri("https://ntfy.sh/"));
    }

    [Fact]
    public void A_server_served_under_a_sub_path_is_published_to_under_that_path()
    {
        var (settings, _) = Parse(Config.Valid((NtfySettings.ServerUrlKey, "https://example.org/ntfy/")));

        settings!.PublishUri.Should().Be(new Uri("https://example.org/ntfy/"));
    }

    [Theory]
    [InlineData("ftp://ntfy.test")]
    [InlineData("ntfy.test")]
    [InlineData("https://user:pw@ntfy.test")]
    [InlineData("https://ntfy.test/?auth=x")]
    [InlineData("https://ntfy.test/#frag")]
    public void A_server_url_that_is_not_a_plain_http_url_is_refused(string url)
    {
        var (settings, error) = Parse(Config.Valid((NtfySettings.ServerUrlKey, url)));

        settings.Should().BeNull();
        error.Should().Contain("Server URL");
    }

    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    [InlineData("slash/topic")]
    [InlineData("ąę")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void A_topic_ntfy_would_refuse_is_refused(string topic)
    {
        var (settings, error) = Parse(Config.Valid((NtfySettings.TopicKey, topic)));

        settings.Should().BeNull();
        error.Should().Contain("Topic");
    }

    [Fact]
    public void An_access_token_authorizes_as_a_bearer()
    {
        var (settings, _) = Parse(Config.Valid());

        settings!.Authorization!.ToString().Should().Be($"Bearer {Config.Token}");
    }

    [Fact]
    public void A_username_and_password_authorize_as_basic()
    {
        var config = Config.Valid((NtfySettings.AccessTokenKey, ""), (NtfySettings.UsernameKey, "svc"), (NtfySettings.PasswordKey, "pä ss"));

        var (settings, _) = Parse(config);

        settings!.Authorization!.Scheme.Should().Be("Basic");
        System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(settings.Authorization.Parameter!)).Should().Be("svc:pä ss");
    }

    [Fact]
    public void No_credentials_publish_anonymously()
    {
        var (settings, _) = Parse(Config.Valid((NtfySettings.AccessTokenKey, "")));

        settings!.Authorization.Should().BeNull();
    }

    [Theory]
    [InlineData(Config.Token, "svc", "")]
    [InlineData(Config.Token, "", "secret-password")]
    [InlineData("", "svc", "")]
    [InlineData("", "", "secret-password")]
    [InlineData("", "a:b", "secret-password")]
    public void Ambiguous_or_partial_credentials_are_refused_without_echoing_them(string token, string username, string password)
    {
        var config = Config.Valid(
            (NtfySettings.AccessTokenKey, token), (NtfySettings.UsernameKey, username), (NtfySettings.PasswordKey, password));

        var (settings, error) = Parse(config);

        settings.Should().BeNull();
        error.Should().NotContain(Config.Token).And.NotContain("secret-password");
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("True", true)]
    [InlineData("false", false)]
    [InlineData("False", false)]
    [InlineData(" False ", false)]
    [InlineData("garbage", true)]
    public void System_alerts_are_forwarded_unless_switched_off(string? stored, bool expected)
    {
        NtfySettings.ForwardsSystemAlerts(stored).Should().Be(expected);
    }

    [Theory]
    [InlineData("tk_abc\ndef")]
    [InlineData("tk_abc def")]
    [InlineData("tk_abc\0")]
    public void A_token_the_authorization_header_cannot_carry_is_refused_rather_than_thrown(string token)
    {
        var (settings, error) = Parse(Config.Valid((NtfySettings.AccessTokenKey, token)));

        settings.Should().BeNull();
        error.Should().Contain("access token");
    }

    [Fact]
    public void Printing_the_settings_prints_neither_the_credential_nor_the_topic()
    {
        Parse(Config.Valid()).Settings!.ToString().Should().NotContain(Config.Token).And.NotContain("reeve_home");
    }
}
