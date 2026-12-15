using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// In an <c>xsl:function</c>, the text content of <c>xsl:map-entry</c>, <c>xsl:array-member</c> and
/// <c>xsl:entry</c> gives a text node (XSLT 3.0 §11.4.2), as it does in a template: a parentless
/// node whose path is <c>root()</c>. It gave an internal text item that was not a node, so
/// <c>path()</c> gave the empty sequence and <c>serialize()</c> wrote the text unescaped.
/// </summary>
public sealed class FunctionTextContentValueTests
{
    private const string Root = "Q{http://www.w3.org/2005/xpath-functions}root()";

    private static async Task<string> Run(string function, string test, string version = "3.0")
    {
        var sheet = $"""
            <xsl:stylesheet version="{version}" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                            xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:f="urn:f" exclude-result-prefixes="#all">
              <xsl:output method="text"/>
              <xsl:function name="f:v">{function}</xsl:function>
              <xsl:template match="/">
                <xsl:variable name="v" select="f:v()"/>
                <xsl:value-of select="{test}" separator="|"/>
              </xsl:template>
            </xsl:stylesheet>
            """;
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(sheet);
        return (await transformer.TransformAsync("<z/>")).Trim();
    }

    private const string MapEntry = "<xsl:map><xsl:map-entry key=\"'k'\">a &amp; b</xsl:map-entry></xsl:map>";

    [Fact]
    public async Task A_map_entry_value_is_a_text_node_with_a_path()
        => (await Run(MapEntry, "$v?k instance of text(), path($v?k), root($v?k) is $v?k"))
            .Should().Be($"true|{Root}|true");

    [Fact]
    public async Task A_map_entry_value_is_escaped_by_serialize()
        => (await Run(MapEntry, "serialize($v, map{'method': 'json'})")).Should().Be("{\"k\":\"a &amp; b\"}");

    [Fact]
    public async Task An_array_member_value_is_a_text_node_with_a_path()
        => (await Run("<xsl:array><xsl:array-member><xsl:text>a</xsl:text></xsl:array-member></xsl:array>", "$v(1) instance of text(), path($v(1))", version: "4.0"))
            .Should().Be($"true|{Root}");

    [Fact]
    public async Task A_record_entry_value_is_a_text_node_with_a_path()
        => (await Run("<xsl:record><xsl:entry key=\"k\">a</xsl:entry></xsl:record>", "$v?k instance of text(), path($v?k)", version: "4.0"))
            .Should().Be($"true|{Root}");

    // Control: a map built in a template variable was already right.
    [Fact]
    public async Task A_map_entry_in_a_template_variable_is_a_text_node_with_a_path()
    {
        var sheet = """
            <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" exclude-result-prefixes="#all">
              <xsl:output method="text"/>
              <xsl:template match="/">
                <xsl:variable name="m" as="map(*)"><xsl:map><xsl:map-entry key="'k'">a &amp; b</xsl:map-entry></xsl:map></xsl:variable>
                <xsl:value-of select="$m?k instance of text(), path($m?k), serialize($m, map{'method': 'json'})" separator="|"/>
              </xsl:template>
            </xsl:stylesheet>
            """;
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(sheet);
        (await transformer.TransformAsync("<z/>")).Trim().Should().Be($"true|{Root}|{{\"k\":\"a &amp; b\"}}");
    }
}
