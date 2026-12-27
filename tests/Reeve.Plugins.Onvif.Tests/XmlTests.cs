using AwesomeAssertions;
using Reeve.Plugins.Shared.Onvif;
using Xunit;

namespace Reeve.Plugins.Onvif.Tests;

public class XmlTests
{
    private static string Nested(int depth) =>
        $"<r>{string.Concat(Enumerable.Repeat("<a>", depth))}x{string.Concat(Enumerable.Repeat("</a>", depth))}</r>";

    [Fact]
    public void An_ordinary_document_is_read() => OnvifXml.Parse(Nested(20))!.Value.Should().Be("x");

    [Theory]
    [InlineData("<!DOCTYPE r [<!ENTITY e \"x\">]><r>&e;</r>")]
    [InlineData("<!DOCTYPE r SYSTEM \"http://192.0.2.1/x.dtd\"><r/>")]
    [InlineData("<r><open></r>")]
    [InlineData("")]
    public void A_document_with_a_type_or_with_damage_is_refused(string text) => OnvifXml.Parse(text).Should().BeNull();

    [Fact]
    public void A_document_nested_too_deep_to_walk_is_refused() => (OnvifXml.Parse(Nested(200_000))?.Value).Should().BeNull();
}
