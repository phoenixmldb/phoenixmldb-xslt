using AwesomeAssertions;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// XTSE0650 is a static error (XSLT 3.0 §10.1): an xsl:call-template whose name matches no
/// template visible in the package is reported when the stylesheet is compiled, also when the
/// call is never evaluated. Names that are declared stay valid. Everything is in memory.
/// </summary>
public sealed class CallTemplateNameCheckTests
{
    private const string Head = "<xsl:stylesheet version='3.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'>";

    private static readonly Uri StylesheetBase = new("mem://app/main.xsl");

    private static async Task<string> RunAsync(string body)
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync(Head + body + "</xsl:stylesheet>", StylesheetBase);
        return (await t.TransformAsync("<r/>")).Trim();
    }

    [Theory]
    [InlineData("<xsl:template match='nomatch'><xsl:call-template name='nope'/></xsl:template><xsl:template match='/'>ok</xsl:template>")]
    [InlineData("<xsl:template match='/'><xsl:if test='false()'><xsl:call-template name='nope'/></xsl:if>ok</xsl:template>")]
    [InlineData("<xsl:template match='/'><xsl:call-template name='nope'/></xsl:template>")]
    public async Task A_call_to_an_undeclared_template_is_XTSE0650_when_the_stylesheet_is_compiled(string body)
    {
        var t = new XsltTransformer();
        var load = () => t.LoadStylesheetAsync(Head + body + "</xsl:stylesheet>", StylesheetBase);

        (await load.Should().ThrowAsync<XsltException>(
                because: "a call-template naming no template is a static error, found when the stylesheet is compiled"))
            .Which.Message.Should().StartWith("XTSE0650");
    }

    [Fact]
    public async Task A_call_to_a_template_declared_later_in_the_module_runs()
        => (await RunAsync("<xsl:template match='/'><xsl:call-template name='later'/></xsl:template>"
                + "<xsl:template name='later'>declared</xsl:template>"))
            .Should().Be("declared", because: "the name is declared in this package");

    [Fact]
    public async Task A_call_to_a_template_in_a_namespace_runs()
        => (await RunAsync("<xsl:template match='/' xmlns:p='urn:p'><xsl:call-template name='p:named'/></xsl:template>"
                + "<xsl:template name='q:named' xmlns:q='urn:p'>same expanded name</xsl:template>"))
            .Should().Be("same expanded name", because: "the name is compared as an expanded name, not by its prefix");
}
