using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// fn:transform with delivery-format 'raw': every node of the result comes back as a node of the
/// caller, in its tree. Nodes in a map or an array, attributes, text nodes, the child of an element
/// with no document node over it, and two trees that serialize alike all came back as something
/// else (the inner wrapper, an inner node, nothing, or one shared tree).
/// </summary>
public class TransformRawResultNodeTests
{
    private const string Functions = """
        <xsl:stylesheet xmlns:xsl="http://www.w3.org/1999/XSL/Transform" version="3.0"
            xmlns:mf="http://example.com/mf" exclude-result-prefixes="#all">
          <xsl:function name="mf:in-map" as="item()*" visibility="public">
            <xsl:param name="ctx" as="item()"/>
            <xsl:sequence select="map{'a': ($ctx//book)[1]}"/>
          </xsl:function>
          <xsl:function name="mf:in-array" as="item()*" visibility="public">
            <xsl:param name="ctx" as="item()"/>
            <xsl:sequence select="[($ctx//book)[1]]"/>
          </xsl:function>
          <xsl:function name="mf:attribute" as="item()*" visibility="public">
            <xsl:param name="ctx" as="item()"/>
            <xsl:sequence select="($ctx//book)[2]/@id"/>
          </xsl:function>
          <xsl:function name="mf:text" as="item()*" visibility="public">
            <xsl:param name="ctx" as="item()"/>
            <xsl:sequence select="($ctx//book)[2]/text()"/>
          </xsl:function>
          <xsl:function name="mf:two-trees" as="item()*" visibility="public">
            <xsl:param name="ctx" as="item()"/>
            <xsl:variable name="x" as="element()"><a/></xsl:variable>
            <xsl:variable name="y" as="element()"><a/></xsl:variable>
            <xsl:sequence select="$x, $y"/>
          </xsl:function>
          <xsl:function name="mf:child-of-element" as="item()*" visibility="public">
            <xsl:param name="ctx" as="item()"/>
            <xsl:variable name="e" as="element()"><e><c>t</c><d>u</d></e></xsl:variable>
            <xsl:sequence select="$e/d"/>
          </xsl:function>
        </xsl:stylesheet>
        """;

    private static async Task<string> RawTransform(string function, string returnExpr)
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new PhoenixmlDb.Xslt.XsltTransformProvider();
        var xq = $$"""
            let $doc := parse-xml('<books><book id="b1">one</book><book id="b2">two</book></books>')
            let $r := transform(map {
                'stylesheet-text'  : {{Quote(Functions)}},
                'initial-function' : QName('http://example.com/mf', '{{function}}'),
                'function-params'  : [$doc],
                'delivery-format'  : 'raw'
              })?output
            return {{returnExpr}}
            """;
        return await new PhoenixmlDb.XQuery.XQueryFacade().EvaluateAsync(xq);
    }

    private static string Quote(string s) => "'" + s.Replace("'", "''", System.StringComparison.Ordinal) + "'";

    [Theory]
    [InlineData("in-map", "string($r?a instance of element(book))", "true")]
    [InlineData("in-map", "string($r?a) || ' ' || name($r?a/..)", "one books")]
    [InlineData("in-array", "string($r?1 instance of element(book))", "true")]
    [InlineData("in-array", "string($r?1/@id)", "b1")]
    [InlineData("attribute", "string($r instance of attribute(id))", "true")]
    [InlineData("attribute", "string($r) || ' ' || name($r/..)", "b2 book")]
    [InlineData("text", "string($r instance of text())", "true")]
    [InlineData("text", "string($r) || ' ' || name($r/..)", "two book")]
    [InlineData("two-trees", "string($r[1] is $r[2])", "false")]
    [InlineData("child-of-element", "string($r) || ' ' || name($r/..)", "u e")]
    public async Task A_raw_result_node_is_a_node_of_the_caller(string function, string returnExpr, string expected)
        => (await RawTransform(function, returnExpr)).Should().Be(expected);

    /// <summary>A host store with one document over one element &lt;x&gt; with a child &lt;y&gt;.</summary>
    private static (XdmInMemoryStore Store, XdmDocument Doc, XdmElement X) HostTree()
    {
        var store = new XdmInMemoryStore();
        var docId = store.NextId();
        var xId = store.NextId();
        var yId = store.NextId();
        var doc = new XdmDocument
        {
            StringValueResolver = store.StringValueResolver,
            Id = docId, Document = new PhoenixmlDb.Core.DocumentId(1), Children = [xId], DocumentElement = xId,
        };
        XdmElement Element(PhoenixmlDb.Core.NodeId id, PhoenixmlDb.Core.NodeId parent, string name, PhoenixmlDb.Core.NodeId[] children) => new()
        {
            StringValueResolver = store.StringValueResolver,
            Id = id, Document = new PhoenixmlDb.Core.DocumentId(1), Parent = parent, Namespace = PhoenixmlDb.Core.NamespaceId.None,
            LocalName = name, Attributes = [], Children = children, NamespaceDeclarations = [],
        };
        var x = Element(xId, docId, "x", [yId]);
        store.Register(doc);
        store.Register(x);
        store.Register(Element(yId, xId, "y", []));
        return (store, doc, x);
    }

    private static async Task<PhoenixmlDb.Xdm.XdmSequence> ToSequence(string body, XdmInMemoryStore store, XdmDocument doc)
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync($"""
            <xsl:stylesheet xmlns:xsl="http://www.w3.org/1999/XSL/Transform" version="3.0">
              <xsl:template match="/">{body}</xsl:template>
            </xsl:stylesheet>
            """);
        return await t.TransformToSequenceAsync(PhoenixmlDb.Xdm.XdmSequence.OfNode(doc, store));
    }

    // One owner = keep: a node the host gave in comes back as itself.
    [Fact]
    public async Task A_node_the_host_gave_in_comes_back_as_itself()
    {
        var (store, doc, x) = HostTree();
        var result = await ToSequence("""<xsl:sequence select="*"/>""", store, doc);
        result.Count.Should().Be(1);
        result.Head.Should().BeSameAs(x);
    }

    // A node the run made comes back to the host as a node of its store, not the inner wrapper.
    [Fact]
    public async Task A_node_the_run_made_comes_back_to_the_host_as_a_node()
    {
        var (store, doc, _) = HostTree();
        var result = await ToSequence("""<xsl:variable name="d"><e><c>t</c></e></xsl:variable><xsl:sequence select="$d/e"/>""", store, doc);
        result.Count.Should().Be(1);
        result.Head.Should().BeOfType<XdmElement>().Which.LocalName.Should().Be("e");
    }

    // A host that asks for the value of a transformation gets nodes, not the inner wrapper.
    [Fact]
    public async Task The_value_of_a_transformation_is_a_node_for_a_host()
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync("""
            <xsl:stylesheet xmlns:xsl="http://www.w3.org/1999/XSL/Transform" version="3.0"
                xmlns:mf="http://example.com/mf" exclude-result-prefixes="#all">
              <xsl:function name="mf:e" as="element()" visibility="public">
                <xsl:variable name="d"><e><c>t</c></e></xsl:variable>
                <xsl:sequence select="$d/e"/>
              </xsl:function>
            </xsl:stylesheet>
            """);
        t.SetInitialFunction("e", namespaceUri: "http://example.com/mf");
        var value = await t.TransformToValueAsync(null);
        value.Should().BeOfType<XdmElement>().Which.LocalName.Should().Be("e");
    }
}
