using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// The value of an <c>xsl:map-entry</c> with no <c>select</c> is the result of its sequence
/// constructor (XSLT 3.0 §20.1). Text content (<c>xsl:value-of</c>, literal text) makes text nodes
/// (§11.4.2, §11.6). The entry's value was the serialized form of that text, a string: with
/// <c>a&lt;b&amp;c&gt;d</c> as the text it was the string <c>a&amp;lt;b&amp;amp;c&amp;gt;d</c>.
/// It is now the text node, with the text as its string value.
/// </summary>
public sealed class MapEntryTextContentTests
{
    private static string Sheet(string content, string test, string declarations = "") => $"""
        <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                        xmlns:xs="http://www.w3.org/2001/XMLSchema" exclude-result-prefixes="#all">
          <xsl:output method="text"/>
          <xsl:param name="t" select="'a&lt;b&amp;c&gt;d'"/>
          {declarations}
          <xsl:template match="/">
            <xsl:variable name="m" as="map(*)"><xsl:map><xsl:map-entry key="'k'">{content}</xsl:map-entry></xsl:map></xsl:variable>
            <xsl:value-of select="{test}"/>
          </xsl:template>
        </xsl:stylesheet>
        """;

    private static async Task<string> FromXslt(string stylesheet)
    {
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(stylesheet);
        return await transformer.TransformAsync("<z/>");
    }

    // The same stylesheet run by fn:transform from a query.
    private static async Task<string> FromXQuery(string stylesheet)
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new XsltTransformProvider();
        var literal = stylesheet.Replace("&", "&amp;", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal);
        var xq = $"string(transform(map {{ 'stylesheet-text': '{literal}', 'source-node': parse-xml('<z/>') }})?output)";
        return await new PhoenixmlDb.XQuery.XQueryFacade().EvaluateAsync(xq);
    }

    private static async Task<string> Outcome(Func<Task<string>> run)
    {
        try
        {
            return await run();
        }
        catch (Exception e)
        {
            var code = Regex.Match(e.Message, "[A-Z]{4}[0-9]{4}");
            return "CODE=" + (code.Success ? code.Value : e.GetType().Name);
        }
    }

    [Fact]
    public async Task Value_of_content_gives_a_text_node_with_the_text_from_xslt()
        => (await FromXslt(Sheet("<xsl:value-of select=\"$t\"/>", "($m?k instance of text()) || ' ' || (string($m?k) eq $t)")))
            .Should().Be("true true");

    [Fact]
    public async Task Value_of_content_gives_a_text_node_with_the_text_from_xquery()
        => (await FromXQuery(Sheet("<xsl:value-of select=\"$t\"/>", "($m?k instance of text()) || ' ' || (string($m?k) eq $t)")))
            .Should().Be("true true");

    [Fact]
    public async Task Literal_text_with_markup_characters_gives_a_text_node_with_the_text()
        => (await FromXslt(Sheet("a&lt;b", "($m?k instance of text()) || ' ' || (string($m?k) eq 'a&lt;b')")))
            .Should().Be("true true");

    [Fact]
    public async Task Plain_literal_text_gives_a_text_node()
        => (await FromXslt(Sheet("abc", "($m?k instance of text()) || ' ' || ($m?k eq 'abc')")))
            .Should().Be("true true");

    [Fact]
    public async Task A_carriage_return_in_the_text_is_kept()
        => (await FromXslt(Sheet("<xsl:value-of select=\"'a&#13;b'\"/>", "string-length(string($m?k))")))
            .Should().Be("3");

    [Fact]
    public async Task Element_content_gives_the_element()
        => (await FromXslt(Sheet("<e>x</e>", "($m?k instance of element(e)) || ' ' || string($m?k)")))
            .Should().Be("true x");

    [Fact]
    public async Task A_string_from_xsl_sequence_stays_a_string()
        => (await FromXslt(Sheet("<xsl:sequence select=\"$t\"/>", "($m?k instance of xs:string) || ' ' || ($m?k eq $t)")))
            .Should().Be("true true");

    // xsl:value-of always makes a text node; a zero-length one is removed only in the content of
    // a node (§5.7.2), not from the entry's value.
    [Fact]
    public async Task Empty_text_content_gives_a_zero_length_text_node()
        => (await FromXslt(Sheet("<xsl:value-of select=\"''\"/>", "count($m?k), $m?k instance of text(), string-length($m?k)")))
            .Should().Be("1 true 0");

    // A text node is not an xs:string, and XSLT 3.0 does not convert the values of a map to the
    // declared value type: a map whose entry is text content is not a map(xs:string, xs:string).
    [Fact(Skip = "The values of a declared map type are not checked for xsl:variable yet.")]
    public async Task A_text_content_entry_does_not_match_a_map_of_strings()
        => (await Outcome(() => FromXslt(Sheet("abc", "$s?k",
                "<xsl:variable name=\"s\" as=\"map(xs:string, xs:string)\"><xsl:map><xsl:map-entry key=\"'k'\">abc</xsl:map-entry></xsl:map></xsl:variable>"))))
            .Should().Be("CODE=XTTE0570");
}
