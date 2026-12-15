using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// An attribute or namespace node that is not in an element cannot be serialized by the json output
/// method (Serialization 3.1 §2, sequence normalization: SENR0001), whatever
/// json-node-output-method is. It was written as <c>n="v"</c>, as its value, or as its URI. The
/// adaptive method writes it.
/// </summary>
public sealed class FreeStandingNodeJsonOutputTests
{
    private static async Task<string> Run(string body, string method = "json", string output = "")
    {
        var sheet = $"""
            <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                            xmlns:xs="http://www.w3.org/2001/XMLSchema" exclude-result-prefixes="#all">
              <xsl:output method="{method}" {output}/>
              <xsl:template match="/">
                <xsl:variable name="a" as="attribute()"><xsl:attribute name="n" select="'p&lt;q&quot;&amp;'"/></xsl:variable>
                <xsl:variable name="ns" as="namespace-node()"><xsl:namespace name="q" select="'urn:q'"/></xsl:variable>
                {body}
              </xsl:template>
            </xsl:stylesheet>
            """;
        try
        {
            var transformer = new XsltTransformer();
            await transformer.LoadStylesheetAsync(sheet);
            return (await transformer.TransformAsync("<z/>")).Trim();
        }
        catch (Exception e)
        {
            // An XQuery error carries its code in ErrorCode, an XSLT error in its message.
            var text = (e.GetType().GetProperty("ErrorCode")?.GetValue(e)?.ToString() ?? "") + " " + e.Message;
            var code = Regex.Match(text, "[A-Z]{4}[0-9]{4}");
            return "CODE=" + (code.Success ? code.Value : e.GetType().Name + ": " + e.Message);
        }
    }

    [Fact]
    public async Task An_attribute_at_the_top_level_is_an_error()
        => (await Run("<xsl:sequence select=\"$a\"/>")).Should().Be("CODE=SENR0001");

    [Fact]
    public async Task An_attribute_in_an_array_is_an_error()
        => (await Run("<xsl:sequence select=\"array{$a}\"/>")).Should().Be("CODE=SENR0001");

    [Fact]
    public async Task An_attribute_in_a_map_is_an_error()
        => (await Run("<xsl:sequence select=\"map{'a': $a}\"/>")).Should().Be("CODE=SENR0001");

    [Fact]
    public async Task An_attribute_in_a_map_is_an_error_with_the_text_node_output_method()
        => (await Run("<xsl:sequence select=\"map{'a': $a}\"/>", output: "json-node-output-method=\"text\"")).Should().Be("CODE=SENR0001");

    [Fact]
    public async Task A_namespace_node_in_a_map_is_an_error()
        => (await Run("<xsl:sequence select=\"map{'a': $ns}\"/>")).Should().Be("CODE=SENR0001");

    // Controls: what the change leaves as it was.
    [Fact]
    public async Task The_adaptive_method_writes_an_attribute()
        => (await Run("<xsl:sequence select=\"$a\"/>", method: "adaptive")).Should().Be("n=\"p&lt;q&quot;&amp;\"");

    [Fact]
    public async Task An_element_in_a_map_is_written()
        => (await Run("<xsl:variable name=\"e\" as=\"element()\"><e>a&lt;b</e></xsl:variable><xsl:sequence select=\"map{'a': $e}\"/>"))
            .Should().Be("{\"a\":\"<e>a&lt;b<\\/e>\"}");

    [Fact]
    public async Task Serialize_with_the_json_method_raises_the_same_error()
        => (await Run("<xsl:value-of select=\"serialize(map{'a': $a}, map{'method': 'json'})\"/>", method: "text")).Should().Be("CODE=SENR0001");
}
