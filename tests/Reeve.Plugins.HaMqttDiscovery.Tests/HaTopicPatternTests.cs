using System.Diagnostics;
using Reeve.Plugins.HaMqttDiscovery;

namespace Reeve.Plugins.HaMqttDiscovery.Tests;

public sealed class HaTopicPatternTests
{
    private static HaTopicPattern Pattern(string text)
    {
        HaTopicPattern.TryParse(text, out var pattern, out var problem).Should().BeTrue(problem);
        return pattern!;
    }

    [Theory]
    [InlineData("*", "a", true)]
    [InlineData("*", "a/b/c", true)]
    [InlineData("*", "a/", true)]
    [InlineData("*", "/", true)]
    [InlineData("a/*", "a/", true)]
    [InlineData("a/*", "a/b", true)]
    [InlineData("a/*", "a/b/c", true)]
    [InlineData("a/*", "a", false)]
    [InlineData("a/*", "ab", false)]
    [InlineData("a/*", "b/a/c", false)]
    [InlineData("a/*/set", "a/b/set", true)]
    [InlineData("a/*/set", "a/b/c/set", true)]
    [InlineData("a/*/set", "a/b/set/x", false)]
    [InlineData("cmnd/tasmota_*/POWER", "cmnd/tasmota_1/POWER", true)]
    [InlineData("cmnd/tasmota_*/POWER", "cmnd/tasmota_/POWER", true)]
    [InlineData("cmnd/tasmota_*/POWER", "cmnd/tasmota_1/POWER1", false)]
    [InlineData("**", "a/b", true)]
    [InlineData("a/+/set", "a/b/set", true)]
    [InlineData("a/+/set", "a//set", true)]
    [InlineData("a/+/set", "a/b/c/set", false)]
    [InlineData("a/+/set", "a/set", false)]
    [InlineData("a/+/set", "a/b/set/x", false)]
    [InlineData("+", "abc", true)]
    [InlineData("+", "a/b", false)]
    [InlineData("+/+", "a/b", true)]
    [InlineData("+/+", "a", false)]
    [InlineData("a/#", "a", true)]
    [InlineData("a/#", "a/", true)]
    [InlineData("a/#", "a/b", true)]
    [InlineData("a/#", "a/b/c", true)]
    [InlineData("a/#", "ab", false)]
    [InlineData("a/#", "b/a", false)]
    [InlineData("#", "a", true)]
    [InlineData("#", "a/b/c", true)]
    [InlineData("a/+/#", "a/b", true)]
    [InlineData("a/+/#", "a/b/c/d", true)]
    [InlineData("a/+/#", "a", false)]
    [InlineData("a/*/+/set", "a/x/y/z/set", true)]
    [InlineData("a/*/+/set", "a/set", false)]
    [InlineData("a/b/set", "a/b/set", true)]
    [InlineData("a/b/set", "a/b/set/", false)]
    [InlineData("a/b/set", "a/b/se", false)]
    public void A_pattern_matches_the_whole_topic(string pattern, string topic, bool matches) =>
        Pattern(pattern).IsMatch(topic).Should().Be(matches);

    [Theory]
    [InlineData("Kitchen/+/set", "kitchen/lamp/set")]
    [InlineData("kitchen/#", "Kitchen/lamp")]
    [InlineData("a/LAMP", "a/lamp")]
    public void Matching_is_case_sensitive(string pattern, string topic) =>
        Pattern(pattern).IsMatch(topic).Should().BeFalse();

    [Theory]
    [InlineData("a.b/(x)|[y]", "a.b/(x)|[y]", true)]
    [InlineData("a.b/(x)", "aXb/(x)", false)]
    [InlineData("a?/set", "ab/set", false)]
    [InlineData("^a$/set", "^a$/set", true)]
    [InlineData("a\\*/set", "a\\b/set", true)]
    public void Characters_other_than_the_wildcards_match_only_themselves(string pattern, string topic, bool matches) =>
        Pattern(pattern).IsMatch(topic).Should().Be(matches);

    [Theory]
    [InlineData("", "empty")]
    [InlineData("a+", "+ must fill a whole level")]
    [InlineData("a/b+/c", "+ must fill a whole level")]
    [InlineData("a/+b", "+ must fill a whole level")]
    [InlineData("a#", "# must fill the last level")]
    [InlineData("a/#/b", "# must fill the last level")]
    [InlineData("a/b#", "# must fill the last level")]
    [InlineData("#/#", "# must fill the last level")]
    [InlineData("a\0b", "NUL")]
    public void A_malformed_pattern_is_refused(string text, string problem)
    {
        HaTopicPattern.TryParse(text, out var pattern, out var reason).Should().BeFalse();

        pattern.Should().BeNull();
        reason.Should().Contain(problem);
    }

    [Fact]
    public void A_pattern_over_the_length_limit_is_refused()
    {
        HaTopicPattern.TryParse(new string('a', HaTopicPattern.MaxLength), out _, out _).Should().BeTrue();

        HaTopicPattern.TryParse(new string('a', HaTopicPattern.MaxLength + 1), out _, out var problem).Should().BeFalse();
        problem.Should().Contain("longer than");
    }

    [Fact]
    public void A_pattern_at_the_length_limit_ending_in_a_hash_matches()
    {
        var text = new string('a', HaTopicPattern.MaxLength - 2) + "/#";

        Pattern(text).IsMatch(new string('a', HaTopicPattern.MaxLength - 2) + "/b/c").Should().BeTrue();
    }

    [Theory]
    [InlineData("*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*b", 'a')]
    [InlineData("+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/+/x", '/')]
    [InlineData("*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/*/x", '/')]
    public void A_pattern_that_backtracks_exponentially_in_a_regex_engine_matches_in_linear_time(string pattern, char fill)
    {
        var topic = string.Concat(Enumerable.Repeat(fill == '/' ? "a/" : "a", 4096)) + "c";
        var compiled = Pattern(pattern);

        var watch = Stopwatch.StartNew();
        for (var i = 0; i < 10; i++)
            compiled.IsMatch(topic).Should().BeFalse();
        watch.Stop();

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
    }
}

public sealed class HaCommandTopicPolicyTests
{
    private static HaCommandTopicPolicy Policy(string? configured, string discoveryPrefix = "homeassistant")
    {
        var policy = HaCommandTopicPolicy.Create(configured, discoveryPrefix, out var problem);
        problem.Should().BeNull();
        return policy!;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(" \t ")]
    [InlineData("\v")]
    [InlineData("\u3000")]
    public void A_missing_or_blank_value_allows_every_topic(string? configured)
    {
        var policy = Policy(configured);

        policy.GetPatterns().Should().Equal("*");
        policy.IsAllowed("zigbee2mqtt/lamp/set", out _).Should().BeTrue();
        policy.IsAllowed("any/where/at/all", out _).Should().BeTrue();
    }

    [Theory]
    [InlineData(",")]
    [InlineData("\n")]
    [InlineData("\r\n")]
    [InlineData(" , ,\n")]
    public void A_value_of_separators_only_is_an_empty_list_that_allows_no_topic(string configured)
    {
        var policy = Policy(configured);

        policy.GetPatterns().Should().BeEmpty();
        policy.IsAllowed("zigbee2mqtt/lamp/set", out var reason).Should().BeFalse();
        reason.Should().Contain("matches no pattern");
    }

    [Fact]
    public void Entries_are_split_at_commas_and_line_breaks_and_trimmed()
    {
        var policy = Policy(" zigbee2mqtt/+/set ,\r\n cmnd/# \n\n,tele/x ");

        policy.GetPatterns().Should().Equal("zigbee2mqtt/+/set", "cmnd/#", "tele/x");
        policy.IsAllowed("zigbee2mqtt/lamp/set", out _).Should().BeTrue();
        policy.IsAllowed("cmnd/plug/POWER", out _).Should().BeTrue();
        policy.IsAllowed("tele/x", out _).Should().BeTrue();
        policy.IsAllowed("zigbee2mqtt/bridge/request/permit_join", out var reason).Should().BeFalse();
        reason.Should().Be("it matches no pattern of AllowedCommandTopics");
    }

    [Theory]
    [InlineData("*")]
    [InlineData("#")]
    [InlineData("+/#")]
    [InlineData("$SYS/#")]
    [InlineData("$*")]
    public void A_topic_starting_with_a_dollar_is_never_allowed(string pattern)
    {
        var policy = Policy(pattern);

        policy.IsAllowed("$SYS/broker/clients", out var reason).Should().BeFalse();
        reason.Should().Contain("starts with $");
    }

    [Fact]
    public void A_dollar_further_into_the_topic_is_an_ordinary_character() =>
        Policy("*").IsAllowed("a/$b", out _).Should().BeTrue();

    [Theory]
    [InlineData("homeassistant/switch/x/config")]
    [InlineData("homeassistant/switch/node/x/config")]
    [InlineData("homeassistant/device/x/config")]
    [InlineData("HomeAssistant/switch/x/CONFIG")]
    [InlineData("homeassistant/status")]
    [InlineData("HOMEASSISTANT/STATUS")]
    public void Discovery_config_topics_and_the_status_topic_are_never_allowed(string topic)
    {
        var policy = Policy("*");

        policy.IsAllowed(topic, out var reason).Should().BeFalse();
        reason.Should().Contain("discovery");
    }

    [Fact]
    public void A_command_topic_under_the_discovery_prefix_that_is_not_a_config_is_allowed() =>
        Policy("*").IsAllowed("homeassistant/switch/irrigation/set", out _).Should().BeTrue();

    [Fact]
    public void The_fixed_rules_follow_the_configured_discovery_prefix()
    {
        var policy = Policy("*", "ha");

        policy.IsAllowed("ha/switch/x/config", out _).Should().BeFalse();
        policy.IsAllowed("ha/status", out _).Should().BeFalse();
        policy.IsAllowed("homeassistant/switch/x/config", out _).Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("a/+/set")]
    [InlineData("a/#")]
    [InlineData("a\0b")]
    [InlineData("a\r\nb")]
    [InlineData("a\tb")]
    [InlineData("a\u2028b")]
    [InlineData("a\u202Eb")]
    [InlineData("a\u200Db")]
    [InlineData("a\U000E0041b")]
    public void A_topic_that_cannot_be_published_to_is_never_allowed(string topic) =>
        Policy("*").IsAllowed(topic, out _).Should().BeFalse();

    [Fact]
    public void A_topic_with_a_lone_surrogate_is_never_allowed() =>
        Policy("*").IsAllowed("a" + (char)0xD800 + "b", out _).Should().BeFalse();

    [Fact]
    public void A_malformed_pattern_is_a_configuration_problem_that_names_it()
    {
        var policy = HaCommandTopicPolicy.Create("zigbee2mqtt/+/set, cmnd/a+b", "homeassistant", out var problem);

        policy.Should().BeNull();
        problem.Should().StartWith("AllowedCommandTopics:").And.Contain("cmnd/a+b").And.Contain("+ must fill a whole level");
    }

    [Fact]
    public void More_patterns_than_the_limit_are_a_configuration_problem()
    {
        var configured = string.Join(',', Enumerable.Range(0, HaCommandTopicPolicy.MaxPatterns + 1).Select(i => $"t{i}/#"));

        HaCommandTopicPolicy.Create(configured, "homeassistant", out var problem).Should().BeNull();
        problem.Should().Contain($"at most {HaCommandTopicPolicy.MaxPatterns}");
    }
}
