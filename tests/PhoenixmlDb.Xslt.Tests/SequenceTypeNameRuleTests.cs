using System.Text.RegularExpressions;
using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// An element or attribute name in a sequence type of a stylesheet (instance of, treat as, as=) is
/// tested by local name AND namespace: a prefix takes its stylesheet binding, and an unprefixed
/// element name takes xpath-default-namespace, or no namespace without one (XSLT 3.0 §5.1.2,
/// XPath 3.1 §3.1.2). The prefixes of these names were not resolved and an unprefixed name had no
/// namespace, which a test reads as any namespace.
/// </summary>
public sealed partial class SequenceTypeNameRuleTests
{
    private const string Input = "<d xmlns='urn:d'><elem a='1'/></d>";

    [GeneratedRegex("\\b([A-Z]{4}[0-9]{4})\\b")]
    private static partial Regex ErrorCode();

    private static async Task<string> RunAsync(string select, string xdn = " xpath-default-namespace='urn:d'", string asType = "")
    {
        try
        {
            var t = new XsltTransformer();
            var asAttr = asType.Length > 0 ? $" as=\"{asType}\"" : "";
            await t.LoadStylesheetAsync($"""
                <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                    xmlns:p="urn:p" xmlns:dd="urn:d"{xdn}>
                  <xsl:output method="text"/>
                  <xsl:template match="/">
                    <xsl:variable name="o"><o:elem xmlns:o="urn:other" o:x="1"/></xsl:variable>
                    <xsl:variable name="v"{asAttr} select="{select}"/>
                    <xsl:value-of select="$v"/>
                  </xsl:template>
                </xsl:stylesheet>
                """);
            return (await t.TransformAsync(Input)).Trim();
        }
#pragma warning disable CA1031 // the test reports any error by its code
        catch (Exception e)
#pragma warning restore CA1031
        {
            for (var x = e; x is not null; x = x.InnerException)
            {
                if (x is PhoenixmlDb.XQuery.Execution.XQueryRuntimeException { ErrorCode: { Length: > 0 } runtimeCode })
                    return "ERR " + runtimeCode;
                if (ErrorCode().Match(x.Message) is { Success: true } m)
                    return "ERR " + m.Groups[1].Value;
            }
            return "ERR " + e.GetType().Name;
        }
    }

    [Theory]
    // Unprefixed names take xpath-default-namespace (urn:d here).
    [InlineData("dd:d/dd:elem instance of element(elem)", "true")]
    [InlineData("$o/* instance of element(elem)", "false")]
    [InlineData("count($o/* treat as element(elem))", "ERR XPDY0050")]
    // Prefixed names take their stylesheet binding.
    [InlineData("$o/* instance of element(p:elem)", "false")]
    [InlineData("dd:d/dd:elem instance of element(dd:elem)", "true")]
    [InlineData("$o/*/@* instance of attribute(p:x)", "false")]
    [InlineData("dd:d/dd:elem/@a instance of attribute(a)", "true")]
    [InlineData("(/) instance of document-node(element(p:d))", "false")]
    [InlineData("(/) instance of document-node(element(dd:d))", "true")]
    // An undeclared prefix in a sequence type is a static error, as in a path's kind test.
    [InlineData("$o/* instance of element(zz:elem)", "ERR XPST0081")]
    public async Task A_sequence_type_in_an_expression_tests_the_name_and_the_namespace(string select, string expected)
        => (await RunAsync(select)).Should().Be(expected);

    [Fact]
    public async Task Without_xpath_default_namespace_an_unprefixed_name_is_in_no_namespace()
        => (await RunAsync("$o/* instance of element(elem)", xdn: "")).Should().Be("false");

    [Theory]
    [InlineData("element(elem)", "$o/*", "ERR XTTE0570")]
    [InlineData("element(elem)", "dd:d/dd:elem", "")]
    [InlineData("element(p:elem)", "$o/*", "ERR XTTE0570")]
    [InlineData("document-node(element(p:d))", "/", "ERR XTTE0570")]
    public async Task A_declared_type_tests_the_name_and_the_namespace(string asType, string select, string expected)
        => (await RunAsync(select, asType: asType)).Should().Be(expected);

    /// <summary>A template's declared result type tests an attribute's name and namespace (XTTE0505).</summary>
    [Theory]
    [InlineData("attribute(p:x)", "ERR XTTE0505")]
    [InlineData("attribute(o:x)", "1")]
    public async Task A_template_result_type_tests_the_attribute_namespace(string asType, string expected)
    {
        string result;
        try
        {
            var t = new XsltTransformer();
            await t.LoadStylesheetAsync($"""
                <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"
                    xmlns:p="urn:p" xmlns:o="urn:other">
                  <xsl:output method="text"/>
                  <xsl:template name="t" as="{asType}">
                    <xsl:variable name="e"><o:elem o:x="1"/></xsl:variable>
                    <xsl:sequence select="$e/*/@*"/>
                  </xsl:template>
                  <xsl:template match="/"><xsl:variable name="a" as="attribute()"><xsl:call-template name="t"/></xsl:variable><xsl:value-of select="string($a)"/></xsl:template>
                </xsl:stylesheet>
                """);
            result = (await t.TransformAsync(Input)).Trim();
        }
#pragma warning disable CA1031 // the test reports any error by its code
        catch (Exception e)
#pragma warning restore CA1031
        {
            result = ErrorCode().Match(e.ToString()) is { Success: true } m ? "ERR " + m.Groups[1].Value : "ERR " + e.GetType().Name;
        }
        result.Should().Be(expected);
    }

    // A template's declared document type tests the namespace of its element.
    [Theory]
    [InlineData("document-node(element(p:d))", "<q:d xmlns:q='urn:q'/>", "ERR XTTE0505")]
    [InlineData("document-node(element(p:d))", "<p:d/>", "1")]
    public async Task A_template_result_type_tests_the_document_element_namespace(string asType, string element, string expected)
    {
        string result;
        try
        {
            var t = new XsltTransformer();
            await t.LoadStylesheetAsync($"""
                <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:p="urn:p">
                  <xsl:output method="text"/>
                  <xsl:template name="t" as="{asType}">
                    <xsl:document>{element}</xsl:document>
                  </xsl:template>
                  <xsl:template match="/"><xsl:variable name="d" as="document-node()"><xsl:call-template name="t"/></xsl:variable><xsl:value-of select="count($d/*)"/></xsl:template>
                </xsl:stylesheet>
                """);
            result = (await t.TransformAsync(Input)).Trim();
        }
#pragma warning disable CA1031 // the test reports any error by its code
        catch (Exception e)
#pragma warning restore CA1031
        {
            result = ErrorCode().Match(e.ToString()) is { Success: true } m ? "ERR " + m.Groups[1].Value : "ERR " + e.GetType().Name;
        }
        result.Should().Be(expected);
    }
}
