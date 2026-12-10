namespace Reeve.Plugins.HaMqttDiscovery;

/// <summary>
/// Decides which topics the plugin may publish a device command to. A discovery config names its command topics,
/// and anything that can publish under the discovery prefix can write a config, so a command topic is used only
/// when it passes two checks:
/// <list type="number">
///   <item>Fixed rules that no configuration lifts: the topic is not empty, holds no <c>+</c>, <c>#</c> or NUL
///   (a publish to such a topic is a protocol error), does not start with <c>$</c>, and is neither a discovery
///   config topic (<c>&lt;prefix&gt;/…/config</c>) nor the birth topic <c>&lt;prefix&gt;/status</c>.</item>
///   <item>It matches at least one pattern of <see cref="ConfigKey"/>, as <see cref="HaTopicPattern"/> describes.</item>
/// </list>
/// </summary>
public sealed class HaCommandTopicPolicy
{
    public const string ConfigKey = "AllowedCommandTopics";

    /// <summary>
    /// Every topic the fixed rules leave, which keeps installs from before the allowlist working. Operators tighten it
    /// to the prefixes their devices use.
    /// </summary>
    public const string DefaultValue = "*";

    public const int MaxPatterns = 32;

    private readonly HaTopicPattern[] _patterns;
    private readonly string _discoveryTopicPrefix;
    private readonly string _statusTopic;

    private HaCommandTopicPolicy(HaTopicPattern[] patterns, string discoveryPrefix)
    {
        _patterns = patterns;
        _discoveryTopicPrefix = discoveryPrefix + "/";
        _statusTopic = discoveryPrefix + "/status";
    }

    public IReadOnlyList<string> GetPatterns() => _patterns.Select(pattern => pattern.Text).ToArray();

    /// <summary>
    /// Reads the configured value. A missing value, or one of white space only with no comma or line break, means
    /// <see cref="DefaultValue"/>.
    /// Otherwise the value is split at commas and line breaks, each entry is trimmed, and empty entries are dropped; a
    /// value of separators only, such as <c>,</c> or a line break, is therefore an empty list, which allows no command
    /// topic. Returns null, with
    /// <paramref name="problem"/> set for the operator, when an entry is not a valid pattern or there are more than
    /// <see cref="MaxPatterns"/>.
    /// </summary>
    public static HaCommandTopicPolicy? Create(string? configured, string discoveryPrefix, out string? problem)
    {
        if (configured is null || (string.IsNullOrWhiteSpace(configured) && configured.AsSpan().IndexOfAny(',', '\n', '\r') < 0))
            configured = DefaultValue;

        var entries = configured.Split([',', '\n', '\r'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        if (entries.Length > MaxPatterns)
        {
            problem = $"{ConfigKey}: enter at most {MaxPatterns} patterns; {entries.Length} were given.";
            return null;
        }

        var patterns = new HaTopicPattern[entries.Length];
        for (var i = 0; i < entries.Length; i++)
        {
            if (!HaTopicPattern.TryParse(entries[i], out var pattern, out var patternProblem))
            {
                problem = $"{ConfigKey}: the pattern \"{HaLogText.Safe(entries[i], 64)}\" is not valid: {patternProblem}";
                return null;
            }
            patterns[i] = pattern!;
        }

        problem = null;
        return new HaCommandTopicPolicy(patterns, discoveryPrefix);
    }

    /// <summary>Whether a command may be published to <paramref name="topic"/>; when not, <paramref name="reason"/> says why.</summary>
    public bool IsAllowed(string topic, out string reason)
    {
        if (topic.Length == 0)
        {
            reason = "it is empty";
            return false;
        }
        if (topic.AsSpan().IndexOfAny('+', '#', '\0') >= 0)
        {
            reason = "it holds an MQTT wildcard or NUL, which cannot be published to";
            return false;
        }
        if (HaLogText.HasUnsafeCharacter(topic))
        {
            reason = "it holds a control character, a line or paragraph separator or an invisible format character";
            return false;
        }
        if (topic[0] == '$')
        {
            reason = "it starts with $, which is reserved for the broker";
            return false;
        }
        if (string.Equals(topic, _statusTopic, StringComparison.OrdinalIgnoreCase)
            || (topic.StartsWith(_discoveryTopicPrefix, StringComparison.OrdinalIgnoreCase)
                && topic.EndsWith("/config", StringComparison.OrdinalIgnoreCase)))
        {
            reason = "it is a discovery config topic or the discovery status topic";
            return false;
        }
        foreach (var pattern in _patterns)
        {
            if (pattern.IsMatch(topic))
            {
                reason = string.Empty;
                return true;
            }
        }
        reason = $"it matches no pattern of {ConfigKey}";
        return false;
    }
}

/// <summary>
/// One pattern of <see cref="HaCommandTopicPolicy.ConfigKey"/>. Matching is case-sensitive, like MQTT topics, and
/// covers the whole topic. Every other character matches itself.
/// <list type="bullet">
///   <item><c>*</c> matches any run of characters, <c>/</c> included, the empty run too, and may stand anywhere:
///   <c>*</c> alone matches every topic, <c>a/*</c> matches <c>a/</c> and everything below <c>a/</c> but not
///   <c>a</c>, and <c>cmnd/tasmota_*/POWER</c> matches <c>cmnd/tasmota_1/POWER</c>.</item>
///   <item><c>+</c> must fill a whole level and matches exactly one level, which may be empty: <c>a/+/set</c>
///   matches <c>a/b/set</c> and <c>a//set</c>, not <c>a/b/c/set</c>.</item>
///   <item><c>#</c> must fill the last level and matches its parent and any number of levels below it:
///   <c>a/#</c> matches <c>a</c>, <c>a/b</c> and <c>a/b/c</c>; <c>#</c> alone matches every topic.</item>
/// </list>
/// A pattern is matched by simulating its automaton over the topic, in O(topic length × pattern length) time
/// with no backtracking, so no pattern can make a match take exponential time.
/// </summary>
public sealed class HaTopicPattern
{
    public const int MaxLength = 256;

    private enum TokenKind : byte
    {
        Literal,
        AnyRun,
        AnyRunInLevel,
    }

    private readonly record struct Token(TokenKind Kind, char Literal);

    /// <summary>The pattern matches when any of these token sequences does; <c>x/#</c> is held as <c>x</c> and <c>x/*</c>.</summary>
    private readonly Token[][] _alternatives;

    private HaTopicPattern(string text, Token[][] alternatives)
    {
        Text = text;
        _alternatives = alternatives;
    }

    public string Text { get; }

    public static bool TryParse(string text, out HaTopicPattern? pattern, out string? problem)
    {
        pattern = null;
        if (text.Length == 0)
        {
            problem = "it is empty.";
            return false;
        }
        if (text.Length > MaxLength)
        {
            problem = $"it is longer than {MaxLength} characters.";
            return false;
        }
        if (text.Contains('\0'))
        {
            problem = "it holds NUL.";
            return false;
        }

        var levels = text.Split('/');
        for (var i = 0; i < levels.Length; i++)
        {
            var level = levels[i];
            if (level.Contains('+') && level != "+")
            {
                problem = "+ must fill a whole level, as in a/+/set.";
                return false;
            }
            if (level.Contains('#') && (level != "#" || i != levels.Length - 1))
            {
                problem = "# must fill the last level, as in a/#.";
                return false;
            }
        }

        Token[][] alternatives;
        if (levels[^1] == "#")
        {
            alternatives = levels.Length == 1
                ? [Tokenize("*")]
                : [Tokenize(text[..^2]), Tokenize(text[..^1] + "*")];
        }
        else
        {
            alternatives = [Tokenize(text)];
        }

        pattern = new HaTopicPattern(text, alternatives);
        problem = null;
        return true;
    }

    private static Token[] Tokenize(string text)
    {
        var tokens = new List<Token>(text.Length);
        foreach (var c in text)
        {
            var token = c switch
            {
                '*' => new Token(TokenKind.AnyRun, default),
                '+' => new Token(TokenKind.AnyRunInLevel, default),
                _ => new Token(TokenKind.Literal, c),
            };
            if (token.Kind == TokenKind.AnyRun && tokens.Count > 0 && tokens[^1].Kind == TokenKind.AnyRun)
                continue;
            tokens.Add(token);
        }
        return tokens.ToArray();
    }

    public bool IsMatch(string topic)
    {
        foreach (var tokens in _alternatives)
        {
            if (Matches(tokens, topic))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Runs the token sequence as an automaton whose state i means "the first i tokens have matched". A literal
    /// moves on one character; <c>*</c> and <c>+</c> stay on a character (<c>+</c> only on one that is not
    /// <c>/</c>) and may be skipped without one. All live states advance together, character by character.
    /// </summary>
    private static bool Matches(Token[] tokens, string topic)
    {
        var count = tokens.Length;
        Span<bool> current = stackalloc bool[MaxLength + 2];
        Span<bool> next = stackalloc bool[MaxLength + 2];
        current = current[..(count + 1)];
        next = next[..(count + 1)];

        current[0] = true;
        Close(tokens, current);
        foreach (var c in topic)
        {
            next.Clear();
            var alive = false;
            for (var i = 0; i < count; i++)
            {
                if (!current[i])
                    continue;
                var token = tokens[i];
                switch (token.Kind)
                {
                    case TokenKind.Literal when token.Literal == c:
                        next[i + 1] = true;
                        alive = true;
                        break;
                    case TokenKind.AnyRun:
                    case TokenKind.AnyRunInLevel when c != '/':
                        next[i] = true;
                        alive = true;
                        break;
                }
            }
            if (!alive)
                return false;
            Close(tokens, next);
            var swap = current;
            current = next;
            next = swap;
        }
        return current[count];
    }

    /// <summary>Adds the states reached by skipping wildcards; skips only move forward, so one pass in order suffices.</summary>
    private static void Close(Token[] tokens, Span<bool> states)
    {
        for (var i = 0; i < tokens.Length; i++)
        {
            if (states[i] && tokens[i].Kind != TokenKind.Literal)
                states[i + 1] = true;
        }
    }
}
