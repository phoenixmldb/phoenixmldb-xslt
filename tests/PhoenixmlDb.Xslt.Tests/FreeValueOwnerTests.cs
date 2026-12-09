using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A parentless attribute the transformation makes (xsl:attribute in a sequence) is a node of its
/// own: an id of the run store, a tree ordinal of its own and a store (FreeValues). Such an
/// attribute had no id and no store, so two of them had the same identity key, and its namespace
/// id was read in whatever store the reader had.
/// </summary>
/// <remarks>Public members only, so the file also compiles against the code before the change.</remarks>
public sealed class FreeValueOwnerTests
{
    private const string XslNs = "http://www.w3.org/1999/XSL/Transform";

    private static async Task<string> TransformAsync(string templates, string output = "text")
    {
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(
            $"<xsl:stylesheet version='3.0' xmlns:xsl='{XslNs}' exclude-result-prefixes='#all'>"
            + $"<xsl:output method='{output}' omit-xml-declaration='yes'/>{templates}</xsl:stylesheet>");
        return (await transformer.TransformAsync("<r/>")).Trim();
    }

    /// <summary>
    /// Two attributes made by xsl:attribute are two nodes. Base: both had the id 0 and the tree
    /// ordinal 0, the key <c>is</c> compares, so <c>$a is $b</c> was true.
    /// </summary>
    [Fact]
    public async Task Free_attributes_are_distinct_nodes()
    {
        var result = await TransformAsync(
            "<xsl:template match='/'>"
            + "<xsl:variable name='a' as='attribute()'><xsl:attribute name='n' select=\"'1'\"/></xsl:variable>"
            + "<xsl:variable name='b' as='attribute()'><xsl:attribute name='n' select=\"'1'\"/></xsl:variable>"
            + "<xsl:value-of select='$a is $b, $a is $a' separator='|'/></xsl:template>");

        result.Should().Be("false|true");
    }

    /// <summary>
    /// Two attributes made by xsl:attribute have a document order: one comes before the other. Base:
    /// both had the same identity key, so neither came before the other.
    /// </summary>
    [Fact]
    public async Task Free_attributes_have_a_document_order()
    {
        var result = await TransformAsync(
            "<xsl:template match='/'>"
            + "<xsl:variable name='a' as='attribute()'><xsl:attribute name='n' select=\"'1'\"/></xsl:variable>"
            + "<xsl:variable name='b' as='attribute()'><xsl:attribute name='n' select=\"'1'\"/></xsl:variable>"
            + "<xsl:value-of select='($a &lt;&lt; $b) ne ($b &lt;&lt; $a)'/></xsl:template>");

        result.Should().Be("true");
    }

    /// <summary>
    /// Two free trees the engine makes are distinct, have one order, and keep that order: it is the
    /// same when it is asked again later in the run, after other trees are built. The order of two
    /// trees is that of their tree ordinals, which each free value gets once.
    /// </summary>
    [Fact]
    public async Task Free_attributes_keep_one_order_through_the_run()
    {
        var result = await TransformAsync(
            "<xsl:template match='/'>"
            + "<xsl:variable name='a' as='attribute()'><xsl:attribute name='n' select=\"'1'\"/></xsl:variable>"
            + "<xsl:variable name='b' as='attribute()'><xsl:attribute name='n' select=\"'1'\"/></xsl:variable>"
            + "<xsl:variable name='first' select='$a &lt;&lt; $b'/>"
            + "<xsl:variable name='more'><x><y/></x></xsl:variable>"
            + "<xsl:variable name='c' as='attribute()'><xsl:attribute name='n' select=\"'1'\"/></xsl:variable>"
            + "<xsl:value-of select='$a is $b, ($a &lt;&lt; $b) ne ($b &lt;&lt; $a), "
            + "($a &lt;&lt; $b) eq $first, count($more//*), count(($a, $b, $c, $a) | ())' separator='|'/></xsl:template>");

        result.Should().Be("false|true|true|2|3");
    }

    /// <summary>
    /// The same from a function body: each call makes another node. Base: the two results had the
    /// same identity key, so <c>f:a() is f:a()</c> was true. (Whether a temporary tree is open in
    /// the function body, so which form FreeValues takes, is not checked here.)
    /// </summary>
    [Fact]
    public async Task Free_attributes_from_function_calls_are_distinct_nodes()
    {
        var result = await TransformAsync(
            "<xsl:function name='f:a' as='attribute()' xmlns:f='urn:owner-free-f'><xsl:attribute name='n' select=\"'1'\"/></xsl:function>"
            + "<xsl:template match='/' xmlns:f='urn:owner-free-f'><xsl:variable name='x' select='f:a()'/>"
            + "<xsl:value-of select='f:a() is f:a(), $x is $x' separator='|'/></xsl:template>");

        result.Should().Be("false|true");
    }

    /// <summary>
    /// Keep (passes on base): a free attribute added to an element keeps its name and namespace;
    /// the element takes a copy by URI.
    /// </summary>
    [Fact]
    public async Task Free_attribute_to_element_keeps_name()
    {
        var result = await TransformAsync(
            "<xsl:template match='/'>"
            + "<xsl:variable name='a' as='attribute()'><xsl:attribute name='q:n' namespace='urn:owner-free' select=\"'1'\"/></xsl:variable>"
            + "<out><xsl:sequence select='$a'/></out></xsl:template>", "xml");

        result.Should().Contain("xmlns:q=\"urn:owner-free\"").And.Contain("q:n=\"1\"");
    }

    /// <summary>
    /// Keep (passes on base): a document node that no store holds and that has no children is still a
    /// start node; the transformation constructs its nodes in a store of its own.
    /// </summary>
    [Fact]
    public async Task Storeless_empty_start_document_still_accepted()
    {
        var sheet = new StylesheetParser(new PublicExpressionParser()).Parse(
            $"<xsl:stylesheet version='3.0' xmlns:xsl='{XslNs}'><xsl:template match='/'><out>ok</out></xsl:template></xsl:stylesheet>");
        var source = new XdmDocument { Id = new NodeId(1), Document = new DocumentId(1), Children = [] };
        source.Store.Should().BeNull("the precondition: no store holds the node");

        var result = await new XsltTransformEngine(sheet).TransformAsync(source, new XsltTransformOptions { HasSourceDocument = true });

        result.Should().Be("<out>ok</out>");
    }
}
