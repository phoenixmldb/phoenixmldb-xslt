using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// The value of <c>xsl:map-entry</c> content is the sequence the content makes (XSLT 3.0 §11.6,
/// §21.1.2): text, elements and other items in order, each piece of text a text node of its own
/// (adjacent text is merged only in node content, §5.7.2). Text mixed with other items was dropped
/// in a template, and elements were dropped in a template and in a function.
/// </summary>
public sealed class MapEntryMixedContentTests
{
    private const string Describe =
        "for $v in $m?k return (if ($v instance of text()) then 'T' else if ($v instance of element()) then 'E' "
        + "else if ($v instance of xs:string) then 'S' else if ($v instance of xs:integer) then 'I' else 'O') || '[' || string($v) || ']'";

    private static async Task<string> Run(string content, bool inFunction = false)
    {
        var map = $"<xsl:map><xsl:map-entry key=\"'k'\">{content}</xsl:map-entry></xsl:map>";
        var sheet = $"""
            <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                            xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:f="urn:f" exclude-result-prefixes="#all">
              <xsl:output method="text"/>
              <xsl:function name="f:m">{map}</xsl:function>
              <xsl:template match="/">
                {(inFunction ? "<xsl:variable name=\"m\" select=\"f:m()\"/>" : $"<xsl:variable name=\"m\" as=\"map(*)\">{map}</xsl:variable>")}
                <xsl:value-of select="count($m?k), {Describe}" separator="|"/>
              </xsl:template>
            </xsl:stylesheet>
            """;
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(sheet);
        return (await transformer.TransformAsync("<z/>")).Trim();
    }

    [Theory]
    [InlineData("abc<xsl:sequence select=\"1\"/>", "2|T[abc]|I[1]")]
    [InlineData("<xsl:sequence select=\"'s'\"/>t", "2|S[s]|T[t]")]
    [InlineData("abc<xsl:text>d</xsl:text>", "2|T[abc]|T[d]")]
    [InlineData("<xsl:value-of select=\"'v'\"/><xsl:sequence select=\"2\"/>", "2|T[v]|I[2]")]
    [InlineData("<e/><xsl:sequence select=\"1\"/>", "2|E[]|I[1]")]
    [InlineData("<xsl:sequence select=\"1\"/><e>x</e>y", "3|I[1]|E[x]|T[y]")]
    [InlineData("<xsl:value-of select=\"''\"/><xsl:sequence select=\"1\"/>", "2|T[]|I[1]")]
    public async Task Mixed_content_in_a_template_keeps_every_item_in_order(string content, string expected)
        => (await Run(content)).Should().Be(expected);

    [Theory]
    [InlineData("<e/><xsl:sequence select=\"1\"/>", "2|E[]|I[1]")]
    [InlineData("<xsl:sequence select=\"1\"/><e>x</e>y", "3|I[1]|E[x]|T[y]")]
    public async Task Mixed_content_in_a_function_keeps_every_item_in_order(string content, string expected)
        => (await Run(content, inFunction: true)).Should().Be(expected);

    [Theory]
    [InlineData("<r>{0}</r>", "<r>4|T[abc]|I[1]|E[x]|T[y]</r>")]
    [InlineData("<r><xsl:attribute name=\"a\">{0}</xsl:attribute></r>", "<r a=\"4|T[abc]|I[1]|E[x]|T[y]\"/>")]
    public async Task Mixed_content_built_inside_an_element_or_attribute_keeps_every_item(string around, string expected)
    {
        var body = string.Format(System.Globalization.CultureInfo.InvariantCulture, around,
            "<xsl:variable name=\"m\" as=\"map(*)\"><xsl:map><xsl:map-entry key=\"'k'\">abc<xsl:sequence select=\"1\"/><e>x</e>y</xsl:map-entry></xsl:map></xsl:variable>"
            + $"<xsl:value-of select=\"count($m?k), {Describe}\" separator=\"|\"/>");
        var sheet = $"""
            <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                            xmlns:xs="http://www.w3.org/2001/XMLSchema" exclude-result-prefixes="#all">
              <xsl:output method="xml" omit-xml-declaration="yes"/>
              <xsl:template match="/">{body}</xsl:template>
            </xsl:stylesheet>
            """;
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(sheet);
        (await transformer.TransformAsync("<z/>")).Trim().Should().Be(expected);
    }

    // Controls: content that was already right.
    [Theory]
    [InlineData("<xsl:text>a</xsl:text><xsl:text>b</xsl:text>", "2|T[a]|T[b]")]
    [InlineData("<e>x</e><f/>", "2|E[x]|E[]")]
    [InlineData("a&lt;b", "1|T[a<b]")]
    public async Task Content_of_one_kind_is_unchanged(string content, string expected)
    {
        (await Run(content)).Should().Be(expected);
        (await Run(content, inFunction: true)).Should().Be(expected);
    }

    [Theory]
    [InlineData("abc<xsl:sequence select=\"1\"/>", "2|T[abc]|I[1]")]
    [InlineData("<xsl:sequence select=\"'s'\"/>t", "2|S[s]|T[t]")]
    public async Task Text_with_items_in_a_function_is_unchanged(string content, string expected)
        => (await Run(content, inFunction: true)).Should().Be(expected);
}
