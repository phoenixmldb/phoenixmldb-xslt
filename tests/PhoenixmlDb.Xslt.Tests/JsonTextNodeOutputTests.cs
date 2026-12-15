using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// The json output method writes a node as its serialization by json-node-output-method, by
/// default xml (Serialization 3.1 §10): a text node's "&lt;", "&amp;" and "&gt;" are escaped and a
/// carriage return is a character reference, as <c>serialize()</c> with the json method gives.
/// A text node was written as its string value. An <c>xsl:map-entry</c> with text content gives a
/// text node, so its text is written the same way.
/// </summary>
public sealed class JsonTextNodeOutputTests
{
    private static async Task<string> Run(string body, string method = "json")
    {
        var sheet = $"""
            <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                            xmlns:xs="http://www.w3.org/2001/XMLSchema" exclude-result-prefixes="#all">
              <xsl:output method="{method}"/>
              <xsl:template match="/">
                <xsl:variable name="t" as="text()"><xsl:value-of select="'v&lt;w&amp;&gt;'"/></xsl:variable>
                {body}
              </xsl:template>
            </xsl:stylesheet>
            """;
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(sheet);
        return (await transformer.TransformAsync("<z/>")).Trim();
    }

    [Fact]
    public async Task A_map_entry_with_text_content_is_written_escaped()
        => (await Run("<xsl:map><xsl:map-entry key=\"'a'\">x&lt;y</xsl:map-entry><xsl:map-entry key=\"'b'\"><xsl:value-of select=\"2\"/></xsl:map-entry></xsl:map>"))
            .Should().Be("{\"a\":\"x&lt;y\",\"b\":\"2\"}");

    [Fact]
    public async Task A_carriage_return_in_a_text_node_is_a_character_reference()
        => (await Run("<xsl:map><xsl:map-entry key=\"'k'\">a&#xD;b</xsl:map-entry></xsl:map>"))
            .Should().Be("{\"k\":\"a&#xD;b\"}");

    [Fact]
    public async Task A_text_node_in_a_map_is_written_escaped()
        => (await Run("<xsl:sequence select=\"map{'a': $t}\"/>")).Should().Be("{\"a\":\"v&lt;w&amp;&gt;\"}");

    [Fact]
    public async Task A_text_node_in_an_array_is_written_escaped()
        => (await Run("<xsl:sequence select=\"array{$t}\"/>")).Should().Be("[\"v&lt;w&amp;&gt;\"]");

    // A control: serialize() with the json method, which the output method now matches.
    [Fact]
    public async Task Serialize_with_the_json_method_escapes_a_text_node()
        => (await Run("<xsl:value-of select=\"serialize(map{'a': $t}, map{'method': 'json'})\"/>", method: "text"))
            .Should().Be("{\"a\":\"v&lt;w&amp;&gt;\"}");

    [Fact]
    public async Task Text_without_markup_characters_is_unchanged()
        => (await Run("<xsl:map><xsl:map-entry key=\"'k'\">plain text</xsl:map-entry></xsl:map>")).Should().Be("{\"k\":\"plain text\"}");

    [Fact]
    public async Task Adaptive_output_of_a_text_node_in_a_map_is_escaped_once()
        => (await Run("<xsl:sequence select=\"map{'a': $t}\"/>", method: "adaptive")).Should().Be("map{\"a\":v&lt;w&amp;&gt;}");
}
