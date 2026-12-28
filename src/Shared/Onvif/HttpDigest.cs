using System.Globalization;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Reeve.Plugins.Shared.Onvif;

internal sealed partial class HttpDigest
{
    private const string Sha256 = "SHA-256";
    private const string Md5 = "MD5";
    private const int MostRefusals = 2;

    private readonly string _realm;
    private readonly string _nonce;
    private readonly string? _opaque;
    private readonly string? _algorithm;
    private readonly bool _withQop;
    private readonly bool _isStale;
    private int _uses;
    private int _refusals;

    private HttpDigest(string realm, string nonce, string? opaque, string? algorithm, bool withQop, bool isStale) =>
        (_realm, _nonce, _opaque, _algorithm, _withQop, _isStale) = (realm, nonce, opaque, algorithm, withQop, isStale);

    public static HttpDigest? From(HttpHeaderValueCollection<AuthenticationHeaderValue> challenges) =>
        challenges
            .Where(c => string.Equals(c.Scheme, "Digest", StringComparison.OrdinalIgnoreCase))
            .Select(c => Read(c.Parameter ?? ""))
            .Where(digest => digest is not null)
            .OrderByDescending(digest => string.Equals(digest!._algorithm, Sha256, StringComparison.OrdinalIgnoreCase))
            .FirstOrDefault();

    public bool IsNewAfter(HttpDigest? used) =>
        used is null || _isStale || !IsSameAs(used);

    public bool IsSameAs(HttpDigest other) =>
        (_realm, _nonce, _opaque, _algorithm) == (other._realm, other._nonce, other._opaque, other._algorithm);

    public bool SurvivesAnswer(bool wasRefused) =>
        (wasRefused ? Interlocked.Increment(ref _refusals) : Interlocked.Exchange(ref _refusals, 0)) < MostRefusals;

    public AuthenticationHeaderValue Answer(HttpMethod method, Uri target, string username, string password)
    {
        var uri = target.PathAndQuery;
        var client = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(8));
        var count = Interlocked.Increment(ref _uses).ToString("x8", CultureInfo.InvariantCulture);
        var account = Hash($"{username}:{_realm}:{password}");
        var request = Hash($"{method.Method}:{uri}");
        var response = _withQop
            ? Hash($"{account}:{_nonce}:{count}:{client}:auth:{request}")
            : Hash($"{account}:{_nonce}:{request}");

        var header = new StringBuilder()
            .Append(CultureInfo.InvariantCulture, $"{Named(username)}, realm=\"{Escaped(_realm)}\", ")
            .Append(CultureInfo.InvariantCulture, $"nonce=\"{Escaped(_nonce)}\", uri=\"{uri}\", response=\"{response}\"");
        if (_algorithm is not null)
        {
            header.Append(CultureInfo.InvariantCulture, $", algorithm={_algorithm}");
        }

        if (_opaque is not null)
        {
            header.Append(CultureInfo.InvariantCulture, $", opaque=\"{Escaped(_opaque)}\"");
        }

        if (_withQop)
        {
            header.Append(CultureInfo.InvariantCulture, $", qop=auth, nc={count}, cnonce=\"{client}\"");
        }

        return new AuthenticationHeaderValue("Digest", header.ToString());
    }

    private static string Named(string username) => Ascii.IsValid(username)
        ? $"username=\"{Escaped(username)}\""
        : $"username*=UTF-8''{Uri.EscapeDataString(username)}";

    private static HttpDigest? Read(string parameter)
    {
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match field in Field().Matches(parameter))
        {
            fields.TryAdd(field.Groups["name"].Value,
                field.Groups["quoted"].Success ? Unescaped(field.Groups["quoted"].Value) : field.Groups["plain"].Value);
        }

        var algorithm = fields.GetValueOrDefault("algorithm");
        var known = algorithm is null
            || string.Equals(algorithm, Md5, StringComparison.OrdinalIgnoreCase)
            || string.Equals(algorithm, Sha256, StringComparison.OrdinalIgnoreCase);
        var qop = fields.GetValueOrDefault("qop");
        var offersAuth = qop?.Split(',', StringSplitOptions.TrimEntries).Contains("auth", StringComparer.OrdinalIgnoreCase);
        return known && offersAuth is not false
            && fields.TryGetValue("realm", out var realm) && fields.TryGetValue("nonce", out var nonce)
                ? new HttpDigest(realm, nonce, fields.GetValueOrDefault("opaque"), algorithm, offersAuth is true,
                    string.Equals(fields.GetValueOrDefault("stale"), "true", StringComparison.OrdinalIgnoreCase))
                : null;
    }

    private string Hash(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return Convert.ToHexStringLower(string.Equals(_algorithm, Sha256, StringComparison.OrdinalIgnoreCase)
            ? SHA256.HashData(bytes)
            : MD5.HashData(bytes));
    }

    private static string Escaped(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static string Unescaped(string value) => EscapedCharacter().Replace(value, "$1");

    [GeneratedRegex("(?<name>[A-Za-z0-9_-]+)\\s*=\\s*(?:\"(?<quoted>(?:[^\"\\\\]|\\\\.)*)\"|(?<plain>[^\\s,\"]+))",
        RegexOptions.NonBacktracking)]
    private static partial Regex Field();

    [GeneratedRegex("\\\\(.)", RegexOptions.NonBacktracking)]
    private static partial Regex EscapedCharacter();
}
