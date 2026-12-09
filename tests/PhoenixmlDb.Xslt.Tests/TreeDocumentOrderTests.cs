using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// The nodes of a tree a stylesheet builds are in document order: the document node, then each
/// element, its attributes and then its children, and the nodes of a sequence in the order they were
/// written. The ids that order them were given out of that order: a comment or a processing
/// instruction before the text written before it, attributes after the children, the document node
/// after its children, and the attributes of a copy after the copy's children.
/// </summary>
public sealed class TreeDocumentOrderTests
{
    private static async Task<string> RunAsync(string variables, string select)
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync($"""
            <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="text"/>
              <xsl:attribute-set name="s"><xsl:attribute name="s1">1</xsl:attribute><xsl:attribute name="s2">2</xsl:attribute></xsl:attribute-set>
              <xsl:template match="/">
                {variables}
                <xsl:value-of select="{select}"/>
              </xsl:template>
            </xsl:stylesheet>
            """);
        return (await t.TransformAsync("<in/>")).Trim();
    }

    private const string Kinds = "! (if (. instance of document-node()) then 'D' else if (. instance of element()) then 'E' "
        + "else if (. instance of attribute()) then 'A' else if (. instance of text()) then 'T' "
        + "else if (. instance of comment()) then 'C' else 'P')";

    private const string TextThenComment = """<xsl:variable name="v"><xsl:text>t</xsl:text><xsl:comment>c</xsl:comment><xsl:text>u</xsl:text><xsl:processing-instruction name="p">x</xsl:processing-instruction></xsl:variable>""";
    private const string Element = """<xsl:variable name="v"><e><xsl:attribute name="a">1</xsl:attribute><xsl:attribute name="b">2</xsl:attribute><xsl:attribute name="a">3</xsl:attribute><c/><d/></e></xsl:variable>""";

    [Theory]
    // A comment or a PI follows the text written before it.
    [InlineData("text-comment-pi", TextThenComment, "string-join(($v/comment() | $v/text() | $v/processing-instruction()) " + Kinds + ", '')", "TCTP")]
    // Attributes come before the children; a replaced attribute keeps its place, with the last value.
    [InlineData("attrs-before-children", Element, "string-join(($v/e/d | $v/e/c | $v/e/@*) " + Kinds + ", '')", "AAEE")]
    [InlineData("attr-names-in-order", Element, "string-join(($v/e/@* | $v/e/c) ! name(), ' ')", "a b c")]
    [InlineData("last-wins-value", Element, "string($v/e/@a)", "3")]
    // The document node comes before its children.
    [InlineData("document-first", Element, "string-join(($v/e | $v) " + Kinds + ", '')", "DE")]
    [InlineData("document-before-element", Element, "string($v &lt;&lt; $v/e)", "true")]
    // The attributes of a copy come before the copy's children.
    [InlineData("copy-of-element-in-document", Element + """<xsl:variable name="w"><xsl:copy-of select="$v/e"/></xsl:variable>""",
        "string-join(($w/e/c | $w/e/@*) " + Kinds + ", '')", "AAE")]
    [InlineData("copy-of-element-variable", Element + """<xsl:variable name="w" as="element()"><xsl:copy-of select="$v/e"/></xsl:variable>""",
        "string-join(($w/c | $w/@*) " + Kinds + ", '')", "AAE")]
    // xsl:copy with an attribute set, and a literal element with one: the set's attributes come before the children.
    [InlineData("xsl-copy-attribute-set", Element + """<xsl:variable name="w"><xsl:for-each select="$v/e"><xsl:copy use-attribute-sets="s"><xsl:copy-of select="node()"/></xsl:copy></xsl:for-each></xsl:variable>""",
        "string-join(($w/e/c | $w/e/@*) " + Kinds + ", '')", "AAE")]
    [InlineData("literal-attribute-set", """<xsl:variable name="w"><f xsl:use-attribute-sets="s" g="3"><c/></f></xsl:variable>""",
        "string-join(($w/f/c | $w/f/@*) " + Kinds + ", '')", "AAAE")]
    // A copy of a whole document: its elements' attributes come before their children.
    [InlineData("copy-of-document", Element + """<xsl:variable name="w"><xsl:copy-of select="$v"/></xsl:variable>""",
        "string-join(($w/e/c | $w/e/@*) " + Kinds + ", '')", "AAE")]
    // A copy of a document into a variable with as="document-node()" (a copy made as a sequence item).
    [InlineData("copy-of-document-item", Element + """<xsl:variable name="w" as="document-node()"><xsl:copy-of select="$v"/></xsl:variable>""",
        "string-join(($w/e/c | $w/e/@*) " + Kinds + ", '')", "AAE")]
    public async Task A_built_tree_is_in_document_order(string row, string variables, string select, string expected)
        => (await RunAsync(variables, select)).Should().Be(expected, row);
}
