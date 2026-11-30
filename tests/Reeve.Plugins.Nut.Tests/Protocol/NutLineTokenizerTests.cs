using AwesomeAssertions;
using Reeve.Plugins.Nut.Protocol;

namespace Reeve.Plugins.Nut.Tests.Protocol;

public sealed class NutLineTokenizerTests
{
    [Fact]
    public void Quoted_value_keeps_its_spaces()
    {
        NutLineTokenizer.Tokenize("VAR ups1 ups.status \"OL CHRG\"")
            .Should().Equal("VAR", "ups1", "ups.status", "OL CHRG");
    }

    [Fact]
    public void Escaped_quote_and_backslash_are_unescaped()
    {
        var tokens = NutLineTokenizer.Tokenize("VAR u d \"say \\\"hi\\\" \\\\ ok\"");

        tokens[^1].Should().Be("say \"hi\" \\ ok");
    }

    [Fact]
    public void Empty_quoted_value_is_an_empty_token()
    {
        var tokens = NutLineTokenizer.Tokenize("VAR u v \"\"");

        tokens.Should().HaveCount(4);
        tokens[^1].Should().BeEmpty();
    }

    [Fact]
    public void Err_line_splits_into_two_tokens()
    {
        NutLineTokenizer.Tokenize("ERR DATA-STALE").Should().Equal("ERR", "DATA-STALE");
    }

    [Fact]
    public void Unterminated_quote_throws()
    {
        var act = () => NutLineTokenizer.Tokenize("VAR u v \"abc");

        act.Should().Throw<NutProtocolException>();
    }

    [Fact]
    public void Dangling_backslash_throws()
    {
        var act = () => NutLineTokenizer.Tokenize("VAR u v \"abc\\");

        act.Should().Throw<NutProtocolException>();
    }
}
