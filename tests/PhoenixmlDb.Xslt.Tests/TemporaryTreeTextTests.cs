using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A temporary tree keeps the whitespace text nodes its sequence constructor writes, also beside a
/// single element (XSLT 3.0: xsl:strip-space does not apply to temporary trees). They were dropped
/// beside one element, as a serialize-and-parse of the tree did.
/// </summary>
public sealed class TemporaryTreeTextTests
{
    private static async Task<string> RunAsync(string body, string select)
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync($"""
            <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="text"/>
              <xsl:template match="/">
                <xsl:variable name="r">{body}</xsl:variable>
                <xsl:value-of select="{select}"/>
              </xsl:template>
            </xsl:stylesheet>
            """);
        return (await t.TransformAsync("<in/>")).Trim();
    }

    [Theory]
    [InlineData("<xsl:text> </xsl:text><e/>", "count($r/node())", "2")]
    [InlineData("<e/><xsl:text>&#10;</xsl:text>", "count($r/text())", "1")]
    [InlineData("<xsl:text> </xsl:text><e/>", "string-length(string($r))", "1")]
    // Beside two elements, or with other text, they were kept before too.
    [InlineData("<xsl:text> </xsl:text><e/><f/>", "count($r/node())", "3")]
    [InlineData("<xsl:text>x</xsl:text><e/>", "count($r/node())", "2")]
    public async Task Whitespace_text_beside_one_element_stays_in_the_tree(string body, string select, string expected)
        => (await RunAsync(body, select)).Should().Be(expected);
}
