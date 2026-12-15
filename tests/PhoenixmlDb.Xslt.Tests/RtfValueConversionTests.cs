using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A variable with content and no <c>as</c> is a temporary tree, a document node (XSLT 3.0 §9.4).
/// Returned by an <c>xsl:function</c> without <c>as</c> (item()*), or taken with <c>select</c> by
/// <c>xsl:map-entry</c>, <c>xsl:array</c> or <c>xsl:array-member</c>, it stays a document node: a
/// path into it raised XPTY0019 ("not a node").
/// </summary>
public sealed class RtfValueConversionTests
{
    private static async Task<string> Run(string body, string functions = "", string version = "3.0")
    {
        var sheet = $"""
            <xsl:stylesheet version="{version}" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                            xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:f="urn:f" exclude-result-prefixes="#all">
              <xsl:output method="text"/>
              {functions}
              <xsl:template match="/">
                <xsl:variable name="t"><a><b>1</b></a></xsl:variable>
                {body}
              </xsl:template>
            </xsl:stylesheet>
            """;
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(sheet);
        return (await transformer.TransformAsync("<z/>")).Trim();
    }

    private static string Tree(string asAttr = "") =>
        $"<xsl:function name=\"f:tree\"{asAttr}><xsl:variable name=\"v\"><a><b>1</b></a></xsl:variable><xsl:sequence select=\"$v\"/></xsl:function>";

    [Fact]
    public async Task A_function_without_as_returns_the_tree_as_a_document_node()
        => (await Run("<xsl:value-of select=\"count(f:tree()//*), f:tree() instance of document-node(), f:tree() instance of element()\" separator=\"|\"/>", Tree()))
            .Should().Be("2|true|false");

    [Fact]
    public async Task A_map_entry_with_select_keeps_the_tree_as_a_document_node()
        => (await Run("<xsl:variable name=\"m\" as=\"map(*)\"><xsl:map><xsl:map-entry key=\"'k'\" select=\"$t\"/></xsl:map></xsl:variable><xsl:value-of select=\"count($m?k//*), $m?k instance of document-node()\" separator=\"|\"/>"))
            .Should().Be("2|true");

    [Fact]
    public async Task An_array_with_select_keeps_the_tree_as_a_document_node()
        => (await Run("<xsl:variable name=\"r\" as=\"array(*)\"><xsl:array select=\"$t\"/></xsl:variable><xsl:value-of select=\"count($r(1)//*), $r(1) instance of document-node()\" separator=\"|\"/>", version: "4.0"))
            .Should().Be("2|true");

    [Fact]
    public async Task An_array_member_with_select_keeps_the_tree_as_a_document_node()
        => (await Run("<xsl:variable name=\"r\" as=\"array(*)\"><xsl:array><xsl:array-member select=\"$t\"/></xsl:array></xsl:variable><xsl:value-of select=\"count($r(1)//*), $r(1) instance of document-node()\" separator=\"|\"/>", version: "4.0"))
            .Should().Be("2|true");

    // Controls: forms that were already right.
    [Fact]
    public async Task A_function_with_as_document_node_returns_a_document_node()
        => (await Run("<xsl:value-of select=\"count(f:tree()//*)\"/>", Tree(" as=\"document-node()\""))).Should().Be("2");

    [Fact]
    public async Task A_map_constructor_in_xpath_keeps_the_tree_as_a_document_node()
        => (await Run("<xsl:variable name=\"m\" select=\"map{'k': $t}\"/><xsl:value-of select=\"count($m?k//*), $m?k instance of document-node()\" separator=\"|\"/>"))
            .Should().Be("2|true");
}
