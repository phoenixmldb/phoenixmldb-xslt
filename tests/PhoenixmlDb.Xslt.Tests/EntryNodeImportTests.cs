using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A node of another store given to a transformation at the start (a stylesheet parameter, a
/// template parameter of fn:transform) is read as the transformation's own copy of its whole tree
/// (BUGS.md #124). Its ids name other nodes in the transformation's store, so a read there of its
/// parent or its siblings found another node or none.
/// </summary>
public sealed class EntryNodeImportTests
{
    private const string XslNs = "http://www.w3.org/1999/XSL/Transform";

    /// <summary>&lt;a&gt;&lt;b/&gt;&lt;b/&gt;&lt;/a&gt; in <paramref name="store"/>: ids 1 (document), 2 (a), 3 and 4 (b).</summary>
    private static (XdmDocument Doc, XdmElement B1, XdmElement B2) SourceABB(XdmInMemoryStore store)
    {
        var docId = store.NextId();
        var aId = store.NextId();
        var b1Id = store.NextId();
        var b2Id = store.NextId();
        var doc = new XdmDocument
        {
            StringValueResolver = store.StringValueResolver,
            Id = docId, Document = new DocumentId(1), Children = [aId], DocumentElement = aId,
        };
        var a = Element(store, aId, docId, "a", [b1Id, b2Id]);
        var b1 = Element(store, b1Id, aId, "b", []);
        var b2 = Element(store, b2Id, aId, "b", []);
        store.Register(doc);
        store.Register(a);
        store.Register(b1);
        store.Register(b2);
        return (doc, b1, b2);
    }

    private static XdmElement Element(XdmInMemoryStore store, NodeId id, NodeId parent, string name, NodeId[] children) => new()
    {
        StringValueResolver = store.StringValueResolver,
        Id = id, Document = new DocumentId(1), Namespace = NamespaceId.None, LocalName = name, Children = children, Attributes = [],
        NamespaceDeclarations = [], Parent = parent,
    };

    /// <summary>The transformation's store: &lt;x/&gt; with ids 1 (document) and 2 (x), the ids the source gives its own nodes.</summary>
    private static XdmDocument RunStore(XdmInMemoryStore store)
    {
        var docId = store.NextId();
        var xId = store.NextId();
        store.Register(new XdmDocument
        {
            StringValueResolver = store.StringValueResolver,
            Id = docId, Document = new DocumentId(1), Children = [xId], DocumentElement = xId,
        });
        store.Register(Element(store, xId, docId, "x", []));
        return (XdmDocument)store.GetNode(docId)!;
    }

    private static async Task<string> TransformAsync(string body, XdmInMemoryStore run, XdmDocument runDoc,
        params (string Name, object Value)[] parameters)
    {
        var transformer = new XsltTransformer();
        var declarations = string.Concat(parameters.Select(p => $"<xsl:param name='{p.Name}'/>"));
        await transformer.LoadStylesheetAsync(
            $"<xsl:stylesheet version='3.0' xmlns:xsl='{XslNs}' exclude-result-prefixes='#all'>"
            + $"<xsl:output method='text'/>{declarations}<xsl:template match='/'>{body}</xsl:template></xsl:stylesheet>");
        foreach (var (name, value) in parameters)
            transformer.SetParameter(name, value);
        return (await transformer.TransformAsync(XdmSequence.OfNode(runDoc, run))).Trim();
    }

    /// <summary>
    /// A stylesheet parameter: xsl:number of the second b. Base: b's parent id was read in the run
    /// store, where it names x, which has no b, so the number was wrong.
    /// </summary>
    [Fact]
    public async Task Stylesheet_parameter_from_other_store_is_numbered_in_its_own_tree()
    {
        var source = new XdmInMemoryStore();
        var (_, _, b2) = SourceABB(source);
        var run = new XdmInMemoryStore();
        var runDoc = RunStore(run);
        run.GetNode(b2.Parent!.Value).Should().BeOfType<XdmElement>().Which.LocalName.Should().Be("x",
            "the precondition: the run store gives b's parent id to another node");

        var result = await TransformAsync("<xsl:number select='$p'/>", run, runDoc, ("p", b2));

        result.Should().Be("2");
    }

    /// <summary>
    /// A template parameter of fn:transform: the inner transformation has a store of its own, and
    /// the parameter is a node of the outer one. Base: xsl:number read b's parent id in the inner
    /// store and gave a wrong number.
    /// </summary>
    [Fact]
    public async Task Transform_template_parameter_from_calling_run_is_numbered_in_its_own_tree()
    {
        const string inner =
            $"<xsl:stylesheet version='3.0' xmlns:xsl='{XslNs}'>"
            + "<xsl:template name='t'><xsl:param name='q'/><xsl:number select='$q'/></xsl:template></xsl:stylesheet>";
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(
            $"<xsl:stylesheet version='3.0' xmlns:xsl='{XslNs}' exclude-result-prefixes='#all'>"
            + "<xsl:output method='text'/><xsl:param name='inner'/>"
            + "<xsl:template match='/'><xsl:value-of select=\"string(transform(map{'stylesheet-text': string($inner), "
            + "'initial-template': QName('', 't'), 'delivery-format': 'raw', "
            + "'template-params': map{QName('', 'q'): (//b)[2]}})?output)\"/></xsl:template></xsl:stylesheet>");
        transformer.SetParameter("inner", inner);

        var result = (await transformer.TransformAsync("<a><b/><b/></a>")).Trim();

        result.Should().Be("2");
    }

    /// <summary>A host's resolver that serves one document, a node of a store of its own, as the only source of resources.</summary>
    private sealed class HostDocuments(string uri, XdmDocument document) : PhoenixmlDb.XQuery.Security.ResourceResolverBase
    {
        public override bool SuppliesAllContent => true;

        public override XdmDocument? ResolveDocument(string requested, PhoenixmlDb.XQuery.Security.ResourceAccessKind access)
            => requested == uri ? document : null;
    }

    /// <summary>
    /// doc() of a document a host's resolver returns from another store. Base: xsl:number read b's
    /// parent id in the run store and gave a wrong number. The document read two times, and a
    /// parameter from its tree, are nodes of one copy.
    /// </summary>
    [Fact]
    public async Task Host_resolver_document_from_other_store_is_numbered_in_its_own_tree()
    {
        const string uri = "urn:entry-import:host-doc";
        var source = new XdmInMemoryStore();
        var (doc, _, b2) = SourceABB(source);
        var run = new XdmInMemoryStore();
        var runDoc = RunStore(run);
        run.GetNode(b2.Parent!.Value).Should().BeOfType<XdmElement>().Which.LocalName.Should().Be("x",
            "the precondition: the run store gives b's parent id to another node");

        var transformer = new XsltTransformer
        {
            ResourcePolicy = PhoenixmlDb.XQuery.Security.ResourcePolicy.CreateBuilder()
                .WithResourceResolver(new HostDocuments(uri, doc)).Build(),
        };
        await transformer.LoadStylesheetAsync(
            $"<xsl:stylesheet version='3.0' xmlns:xsl='{XslNs}' exclude-result-prefixes='#all'>"
            + "<xsl:output method='text'/><xsl:param name='p'/><xsl:template match='/'>"
            + $"<xsl:number select=\"doc('{uri}')//b[2]\"/>|<xsl:value-of select=\"doc('{uri}') is doc('{uri}'), "
            + $"$p is doc('{uri}')//b[2]\" separator='|'/></xsl:template></xsl:stylesheet>");
        transformer.SetParameter("p", b2);

        var result = (await transformer.TransformAsync(XdmSequence.OfNode(runDoc, run))).Trim();

        result.Should().Be("2|true|true");
    }

    /// <summary>
    /// Two stylesheet parameters from one tree are nodes of one copy: one parent, in document order,
    /// with the same root. Two copies would give two parents and two roots.
    /// </summary>
    [Fact]
    public async Task Two_parameters_from_one_tree_are_in_one_copy()
    {
        var source = new XdmInMemoryStore();
        var (_, b1, b2) = SourceABB(source);
        var run = new XdmInMemoryStore();
        var runDoc = RunStore(run);

        var result = await TransformAsync(
            "<xsl:value-of select=\"$p1/.. is $p2/.., $p1 &lt;&lt; $p2, root($p1) is root($p2), count(root($p1)//b), "
            + "$p1/.. is /*\" separator='|'/>",
            run, runDoc, ("p1", b1), ("p2", b2));

        result.Should().Be("true|true|true|2|false");
    }
}
