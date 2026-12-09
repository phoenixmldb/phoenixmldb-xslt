using System.Globalization;
using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Parser;
using PhoenixmlDb.Xslt.Ast;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// An <see cref="IExpressionParser"/> built from public types only, so that a test can compile a
/// stylesheet with the public <see cref="StylesheetParser"/> as a host would.
/// </summary>
internal sealed class PublicExpressionParser : IExpressionParser
{
    private readonly XQueryParserFacade _parser = new() { AllowNamespaceAxis = true };

    public XQueryExpression Parse(string expression) => _parser.Parse(expression);
}

/// <summary>
/// A node of another store, handed to a transformation, names its parent, children, attributes and
/// namespaces by ids of its own store (BUGS.md #124). Two stores give the same ids to different
/// nodes, and the same namespace ids to different URIs, so a read of such an id in the
/// transformation's store found another node or another URI. Pattern matching, fn:nilled, copies,
/// snapshots, the base URI of a copy and copies written to the output now read them in the node's
/// own store.
/// </summary>
/// <remarks>
/// Each test first shows that the two stores really give the same id to different nodes (or the
/// same namespace id to different URIs): without that, the test would pass for the wrong reason.
/// </remarks>
public sealed class NodeOwnerReadTests
{
    private const string XslNs = "http://www.w3.org/1999/XSL/Transform";

    private static string UniqueUri(string kind)
        => "urn:owner-" + kind + ":" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture);

    private static XdmDocument Document(XdmInMemoryStore store, NodeId id, NodeId element) => new()
    {
        StringValueResolver = store.StringValueResolver,
        Id = id, Document = new DocumentId(1), Children = [element], DocumentElement = element,
    };

    private static XdmElement Element(XdmInMemoryStore store, NodeId id, NodeId parent, string name,
        NodeId[] children, NodeId[] attributes, NamespaceId ns, string? prefix, NamespaceBinding[] declarations) => new()
    {
        StringValueResolver = store.StringValueResolver,
        Id = id, Document = new DocumentId(1), Namespace = ns, Prefix = prefix, LocalName = name,
        Attributes = attributes, Children = children, NamespaceDeclarations = declarations, Parent = parent,
    };

    private static XdmElement Element(XdmInMemoryStore store, NodeId id, NodeId parent, string name, NodeId[] children, NodeId[] attributes)
        => Element(store, id, parent, name, children, attributes, NamespaceId.None, null, []);

    private static XdmAttribute Attribute(NodeId id, NodeId parent, string name, string value,
        NamespaceId ns, string? prefix) => new()
    {
        Id = id, Document = new DocumentId(1), Parent = parent, Namespace = ns, Prefix = prefix, LocalName = name, Value = value,
    };

    /// <summary>&lt;a&gt;&lt;b/&gt;&lt;/a&gt; in <paramref name="store"/>: ids 1 (document), 2 (a), 3 (b).</summary>
    private static (XdmDocument Doc, XdmElement A, XdmElement B) SourceAB(XdmInMemoryStore store)
    {
        var docId = store.NextId();
        var aId = store.NextId();
        var bId = store.NextId();
        var doc = Document(store, docId, aId);
        var a = Element(store, aId, docId, "a", [bId], []);
        var b = Element(store, bId, aId, "b", [], []);
        store.Register(doc);
        store.Register(a);
        store.Register(b);
        return (doc, a, b);
    }

    /// <summary>
    /// The transformation's store: &lt;x m="9"&gt;&lt;/x&gt; with ids 1 (document), 2 (x), 3 (the
    /// attribute m), the ids a source built the same way gives its own nodes.
    /// </summary>
    private static XdmDocument RunStore(XdmInMemoryStore store)
    {
        var docId = store.NextId();
        var xId = store.NextId();
        var mId = store.NextId();
        var doc = Document(store, docId, xId);
        store.Register(doc);
        store.Register(Element(store, xId, docId, "x", [], [mId]));
        store.Register(Attribute(mId, xId, "m", "9", NamespaceId.None, null));
        return doc;
    }

    private static async Task<string> TransformAsync(string templates, XdmInMemoryStore run, XdmDocument runDoc, XdmNode parameter,
        string output = "text")
    {
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(
            $"<xsl:stylesheet version='3.0' xmlns:xsl='{XslNs}' exclude-result-prefixes='#all'>"
            + $"<xsl:output method='{output}' omit-xml-declaration='yes'/><xsl:param name='p'/>{templates}</xsl:stylesheet>");
        transformer.SetParameter("p", parameter);
        return (await transformer.TransformAsync(XdmSequence.OfNode(runDoc, run))).Trim();
    }

    // Public route: the public StylesheetParser with a parser made of public types.
    private static XsltPattern MatchPattern(string match)
        => new StylesheetParser(new PublicExpressionParser()).Parse(
                $"<xsl:stylesheet version='3.0' xmlns:xsl='{XslNs}'><xsl:template match='{match}'/></xsl:stylesheet>")
            .Templates.Single(t => t.Match is not null).Match!;

    /// <summary>
    /// Base: the parent step of <c>a/b</c> read b's parent id in the run store (PathPattern), found x,
    /// and the rule did not match.
    /// </summary>
    [Fact]
    public async Task Pattern_parent_step_reads_parent_from_node_owner()
    {
        var source = new XdmInMemoryStore();
        var (doc, a, b) = SourceAB(source);
        var run = new XdmInMemoryStore();
        var runDoc = RunStore(run);
        source.GetNode(b.Parent!.Value).Should().BeSameAs(a);
        run.GetNode(b.Parent!.Value).Should().BeOfType<XdmElement>().Which.LocalName.Should().Be("x",
            "the precondition: the run store gives b's parent id to another node");

        var result = await TransformAsync(
            "<xsl:template match='/'><xsl:apply-templates select='$p//b'/></xsl:template>"
            + "<xsl:template match='a/b'>matched</xsl:template><xsl:template match='b'>plain</xsl:template>",
            run, runDoc, doc);

        result.Should().Be("matched");
    }

    /// <summary>
    /// The pattern itself, through public members only (StylesheetParser, XsltPattern.Matches,
    /// XsltContext.NodeResolver), with a host's resolver that gives another node for the parent's
    /// id. Base: the resolver was read for a node that has a store, and the pattern did not match.
    /// </summary>
    [Fact]
    public void Pattern_reads_parent_in_node_store_not_resolver()
    {
        var source = new XdmInMemoryStore();
        var (_, a, b) = SourceAB(source);
        var other = new XdmInMemoryStore();
        RunStore(other);
        var x = other.GetNode(a.Id);
        x.Should().BeOfType<XdmElement>().Which.LocalName.Should().Be("x", "the precondition: the same id, another node");

        var context = new XsltContext { NodeResolver = id => other.GetNode(id) };

        MatchPattern("a/b").Matches(b, context).Should().BeTrue();
    }

    /// <summary>Keep (passes on base): a node with no store is still read through the host's resolver.</summary>
    [Fact]
    public void Pattern_on_host_context_storeless_node_uses_resolver()
    {
        var store = new XdmInMemoryStore();
        var aId = new NodeId(2);
        var bId = new NodeId(3);
        var a = Element(store, aId, new NodeId(1), "a", [bId], []);
        var b = Element(store, bId, aId, "b", [], []);
        b.Store.Should().BeNull("the precondition: the nodes were never registered");

        var context = new XsltContext { NodeResolver = id => id == aId ? a : null };

        MatchPattern("a/b").Matches(b, context).Should().BeTrue();
    }

    /// <summary>
    /// <c>xsl:copy-of</c> of an attribute in a namespace into a literal result element. Base: its
    /// namespace URI was read in the run store (WriteCopiedAttribute), where the id names another URI.
    /// </summary>
    [Fact]
    public async Task Copy_of_attribute_from_other_store_keeps_namespace()
    {
        var (_, doc, sourceUri, run, runDoc, runUri) = NamespacedSource();

        var result = await TransformAsync(
            "<xsl:template match='/'><out><xsl:copy-of select='$p/*/@*'/></out></xsl:template>", run, runDoc, doc, "xml");

        result.Should().Contain("\"" + sourceUri + "\"").And.NotContain(runUri);
    }

    /// <summary>
    /// <c>xsl:copy-of</c> of an element into a typed variable (CloneSubtreeDeep). Base: the clone took
    /// its attributes by the element's attribute ids from the run store, and so got m="9".
    /// </summary>
    [Fact]
    public async Task Copy_of_element_from_other_store_copies_its_attributes()
    {
        var source = new XdmInMemoryStore();
        var docId = source.NextId();
        var eId = source.NextId();
        var nId = source.NextId();
        var tId = source.NextId();
        var doc = Document(source, docId, eId);
        var e = Element(source, eId, docId, "e", [tId], [nId]);
        // A base URI of its own, so the copy keeps it and is made as a node (not as text).
        e.BaseUri = "http://example.com/owner/a.xml";
        source.Register(doc);
        source.Register(e);
        source.Register(Attribute(nId, eId, "n", "1", NamespaceId.None, null));
        source.Register(new XdmText { Id = tId, Document = new DocumentId(1), Parent = eId, Value = "x" });
        var run = new XdmInMemoryStore();
        var runDoc = RunStore(run);
        run.GetNode(nId).Should().BeOfType<XdmAttribute>().Which.LocalName.Should().Be("m",
            "the precondition: the run store gives the attribute's id to another attribute");

        var result = await TransformAsync(
            "<xsl:template match='/'><xsl:variable name='v' as='element()'><xsl:copy-of select='$p/*'/></xsl:variable>"
            + "<xsl:value-of select=\"string-join($v/@*/(name() || '=' || string(.)), ','), string($v)\" separator='|'/></xsl:template>",
            run, runDoc, doc);

        result.Should().Be("n=1|x");
    }

    /// <summary>fn:snapshot of a node of another store. Base: its ancestors were read in the run store, so the copy's parent was x.</summary>
    [Fact]
    public async Task Snapshot_of_node_from_other_store_rebuilds_its_ancestors()
    {
        var source = new XdmInMemoryStore();
        var (doc, _, b) = SourceAB(source);
        var run = new XdmInMemoryStore();
        var runDoc = RunStore(run);
        run.GetNode(b.Parent!.Value).Should().BeOfType<XdmElement>().Which.LocalName.Should().Be("x",
            "the precondition: the run store gives b's parent id to another node");

        var result = await TransformAsync(
            "<xsl:template match='/'><xsl:value-of select=\"string-join(snapshot($p//b)/ancestor::*/local-name(), '/')\"/></xsl:template>",
            run, runDoc, doc);

        result.Should().Be("a");
    }

    /// <summary>
    /// fn:snapshot of an element in a namespace that declares its prefix. Base: the copy kept the
    /// source's namespace ids, which name another URI in the run store. A type name is not mapped:
    /// its namespace id is the schema type table's, not a store's (no schema here, so not shown).
    /// </summary>
    [Fact]
    public async Task Snapshot_maps_name_and_declaration_namespaces()
    {
        var (_, doc, sourceUri, run, runDoc, _) = NamespacedSource();

        var result = await TransformAsync(
            "<xsl:template match='/'><xsl:variable name='s' select='snapshot($p/*)'/>"
            + "<xsl:value-of select=\"namespace-uri($s), namespace-uri-for-prefix('q', $s)\" separator='|'/></xsl:template>",
            run, runDoc, doc);

        result.Should().Be(sourceUri + "|" + sourceUri);
    }

    /// <summary>
    /// fn:nilled of a typed element of another store with xsi:nil="true". Base: its attribute ids
    /// were read in the run store first, which gives the id of xsi:nil to the attribute m.
    /// </summary>
    [Fact]
    public async Task Nilled_reads_element_attributes_through_owner()
    {
        var source = new XdmInMemoryStore();
        var xsi = source.InternNamespace("http://www.w3.org/2001/XMLSchema-instance");
        var docId = source.NextId();
        var eId = source.NextId();
        var nilId = source.NextId();
        var doc = Document(source, docId, eId);
        var e = new XdmElement
        {
            StringValueResolver = source.StringValueResolver,
            Id = eId, Document = new DocumentId(1), Namespace = NamespaceId.None, LocalName = "e",
            Attributes = [nilId], Children = [], NamespaceDeclarations = [], Parent = docId,
            TypeAnnotation = PhoenixmlDb.Xdm.XdmTypeName.AnyType,
        };
        source.Register(doc);
        source.Register(e);
        source.Register(Attribute(nilId, eId, "nil", "true", xsi, "xsi"));
        var run = new XdmInMemoryStore();
        var runDoc = RunStore(run);
        run.GetNode(nilId).Should().BeOfType<XdmAttribute>().Which.LocalName.Should().Be("m",
            "the precondition: the run store gives the id of xsi:nil to another attribute");

        var result = await TransformAsync("<xsl:template match='/'><xsl:value-of select='nilled($p/*)'/></xsl:template>",
            run, runDoc, doc);

        result.Should().Be("true");
    }

    /// <summary>
    /// <c>xsl:copy-of</c> of an attribute into a typed variable (CopyNodeForAccumulator). Base: the copy
    /// kept the source's namespace id and had no store, so its namespace was read in the run store.
    /// </summary>
    [Fact]
    public async Task Accumulator_attribute_copy_keeps_namespace()
    {
        var (_, doc, sourceUri, run, runDoc, _) = NamespacedSource();

        var result = await TransformAsync(
            "<xsl:template match='/'><xsl:variable name='v' as='attribute()'><xsl:copy-of select='$p/*/@*'/></xsl:variable>"
            + "<xsl:value-of select='namespace-uri($v), name($v)' separator='|'/></xsl:template>",
            run, runDoc, doc);

        result.Should().Be(sourceUri + "|q:n");
    }

    /// <summary>
    /// Keep (passes on base): a node of a temporary tree copied into the run store keeps its namespace;
    /// the tree and the run store are one owner, so the id is kept as it is.
    /// </summary>
    [Fact]
    public async Task Temporary_tree_node_copied_into_run_store_keeps_namespace()
    {
        var uri = UniqueUri("tree");
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(
            $"<xsl:stylesheet version='3.0' xmlns:xsl='{XslNs}' xmlns:q='{uri}' exclude-result-prefixes='#all'>"
            + "<xsl:output method='text'/><xsl:template match='/'><xsl:variable name='t'><q:e/></xsl:variable>"
            + "<xsl:value-of select='namespace-uri(snapshot($t/*)), namespace-uri(copy-of($t/*))' separator='|'/></xsl:template></xsl:stylesheet>");

        (await transformer.TransformAsync("<r/>")).Trim().Should().Be(uri + "|" + uri);
    }

    /// <summary>
    /// <c>xsl:copy-of</c> of an element of another store into a literal result element, written to
    /// the output (SerializeNode). Base: its namespace declaration, its attributes and its children
    /// were read by id in the run store, so the output had the run store's URI, m="9" and "run".
    /// </summary>
    [Fact]
    public async Task Copy_of_element_from_other_store_to_output_keeps_its_content()
    {
        var (doc, sourceUri, run, runDoc, runUri) = ContentSource();

        var result = await TransformAsync(
            "<xsl:template match='/'><out><xsl:copy-of select='$p/*'/></out></xsl:template>", run, runDoc, doc, "xml");

        result.Should().Contain("<q:e xmlns:q=\"" + sourceUri + "\" q:n=\"1\">src</q:e>")
            .And.NotContain(runUri).And.NotContain("m=\"9\"").And.NotContain(">run<");
    }

    /// <summary>
    /// The built-in rule of a mode with on-no-match="deep-copy" applied to an element of another
    /// store (SerializeElement). Base: as for copy-of, the run store's URI, m="9" and "run".
    /// </summary>
    [Fact]
    public async Task Deep_copy_rule_on_element_from_other_store_keeps_its_content()
    {
        var (doc, sourceUri, run, runDoc, runUri) = ContentSource();

        var result = await TransformAsync(
            "<xsl:mode name='d' on-no-match='deep-copy'/>"
            + "<xsl:template match='/'><out><xsl:apply-templates select='$p/*' mode='d'/></out></xsl:template>",
            run, runDoc, doc, "xml");

        result.Should().Contain("<q:e xmlns:q=\"" + sourceUri + "\" q:n=\"1\">src</q:e>")
            .And.NotContain(runUri).And.NotContain("m=\"9\"").And.NotContain(">run<");
    }

    /// <summary>
    /// The base URI that <c>xsl:copy-of</c> into a typed variable gives the copy of an element of
    /// another store (ComputeSourceBaseUri, XmlBaseOf). In the run store the element's attribute id
    /// names an xml:base attribute. Base: that attribute was read as the element's xml:base, so the
    /// copy's base URI was the run store's.
    /// </summary>
    [Fact]
    public async Task Base_uri_of_copy_reads_xml_base_in_node_owner()
    {
        var source = new XdmInMemoryStore();
        var docId = source.NextId();
        var eId = source.NextId();
        var nId = source.NextId();
        var doc = Document(source, docId, eId);
        var e = Element(source, eId, docId, "e", [], [nId]);
        e.BaseUri = "http://example.com/owner/source.xml";
        source.Register(doc);
        source.Register(e);
        source.Register(Attribute(nId, eId, "n", "1", NamespaceId.None, null));

        var run = new XdmInMemoryStore();
        var runDocId = run.NextId();
        var xId = run.NextId();
        var baseId = run.NextId();
        var runDoc = Document(run, runDocId, xId);
        run.Register(runDoc);
        run.Register(Element(run, xId, runDocId, "x", [], [baseId]));
        run.Register(Attribute(baseId, xId, "base", "http://example.com/owner/run/", NamespaceId.Xml, "xml"));
        baseId.Should().Be(nId, "the precondition: the run store gives the attribute's id to another attribute");
        run.GetNode(nId).Should().BeOfType<XdmAttribute>().Which.LocalName.Should().Be("base");

        var result = await TransformAsync(
            "<xsl:template match='/'><xsl:variable name='v' as='element()'><xsl:copy-of select='$p/*'/></xsl:variable>"
            + "<xsl:value-of select='base-uri($v)'/></xsl:template>",
            run, runDoc, doc);

        result.Should().Be("http://example.com/owner/source.xml");
    }

    /// <summary>
    /// &lt;q:e xmlns:q="{source URI}" q:n="1"&gt;src&lt;/q:e&gt; in a store of its own, and the run store
    /// &lt;x m="9"&gt;run&lt;/x&gt; built the same way: the same ids name the attribute m and the text
    /// "run" there, and the same namespace id names another URI.
    /// </summary>
    private static (XdmDocument Doc, string SourceUri, XdmInMemoryStore Run, XdmDocument RunDoc, string RunUri) ContentSource()
    {
        var source = new XdmInMemoryStore();
        var sourceUri = UniqueUri("c");
        var ns = source.InternNamespace(sourceUri);
        var docId = source.NextId();
        var eId = source.NextId();
        var nId = source.NextId();
        var tId = source.NextId();
        var doc = Document(source, docId, eId);
        source.Register(doc);
        source.Register(Element(source, eId, docId, "e", [tId], [nId], ns, "q", [new NamespaceBinding("q", ns)]));
        source.Register(Attribute(nId, eId, "n", "1", ns, "q"));
        source.Register(new XdmText { Id = tId, Document = new DocumentId(1), Parent = eId, Value = "src" });

        var run = new XdmInMemoryStore();
        var runUri = UniqueUri("m");
        var runNs = run.InternNamespace(runUri);
        var runDocId = run.NextId();
        var xId = run.NextId();
        var mId = run.NextId();
        var rtId = run.NextId();
        var runDoc = Document(run, runDocId, xId);
        run.Register(runDoc);
        run.Register(Element(run, xId, runDocId, "x", [rtId], [mId]));
        run.Register(Attribute(mId, xId, "m", "9", NamespaceId.None, null));
        run.Register(new XdmText { Id = rtId, Document = new DocumentId(1), Parent = xId, Value = "run" });

        runNs.Should().Be(ns, "the precondition: the two stores give the same namespace id");
        run.GetNamespaceUri(ns).Should().Be(runUri, "the precondition: the id names another URI in the run store");
        run.GetNode(nId).Should().BeOfType<XdmAttribute>().Which.LocalName.Should().Be("m",
            "the precondition: the run store gives the attribute's id to another attribute");
        run.GetNode(tId).Should().BeOfType<XdmText>().Which.Value.Should().Be("run",
            "the precondition: the run store gives the text's id to another text");
        return (doc, sourceUri, run, runDoc, runUri);
    }

    /// <summary>
    /// &lt;q:e xmlns:q="{source URI}" q:n="1"/&gt; in a store of its own, and the run store, whose
    /// first namespace has the same id as the source's (both are the first store-local id).
    /// </summary>
    private static (XdmInMemoryStore Source, XdmDocument Doc, string SourceUri, XdmInMemoryStore Run, XdmDocument RunDoc, string RunUri)
        NamespacedSource()
    {
        var source = new XdmInMemoryStore();
        var sourceUri = UniqueUri("a");
        var ns = source.InternNamespace(sourceUri);
        var docId = source.NextId();
        var eId = source.NextId();
        var nId = source.NextId();
        var doc = Document(source, docId, eId);
        source.Register(doc);
        source.Register(Element(source, eId, docId, "e", [], [nId], ns, "q", [new NamespaceBinding("q", ns)]));
        source.Register(Attribute(nId, eId, "n", "1", ns, "q"));

        var run = new XdmInMemoryStore();
        var runUri = UniqueUri("m");
        var runNs = run.InternNamespace(runUri);
        var runDoc = RunStore(run);

        runNs.Should().Be(ns, "the precondition: the two stores give the same namespace id");
        source.GetNamespaceUri(ns).Should().Be(sourceUri);
        run.GetNamespaceUri(ns).Should().Be(runUri, "the precondition: the id names another URI in the run store");
        return (source, doc, sourceUri, run, runDoc, runUri);
    }
}
