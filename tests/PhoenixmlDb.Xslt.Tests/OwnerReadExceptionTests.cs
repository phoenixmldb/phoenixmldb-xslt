using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A read of a node of another store that names an id its store does not have is an engine fault
/// (OwnerReadException), which the catches that turn an error into "no match", a dropped message or
/// an xsl:catch result let through. Internal: the type is new with the change.
/// </summary>
public sealed class OwnerReadExceptionTests
{
    /// <summary>&lt;e&gt; in a store of its own, naming a child id its store does not have.</summary>
    private static XdmElement ElementWithMissingChild(XdmInMemoryStore store)
    {
        var docId = store.NextId();
        var eId = store.NextId();
        store.Register(new XdmDocument
        {
            StringValueResolver = store.StringValueResolver,
            Id = docId, Document = new DocumentId(1), Children = [eId], DocumentElement = eId,
        });
        var e = new XdmElement
        {
            StringValueResolver = store.StringValueResolver,
            Id = eId, Document = new DocumentId(1), Namespace = NamespaceId.None, LocalName = "e",
            Children = [new NodeId(99)], Attributes = [], NamespaceDeclarations = [], Parent = docId,
        };
        store.Register(e);
        return e;
    }

    [Fact]
    public void A_missing_child_of_a_node_of_another_store_is_an_owner_read_error()
    {
        var source = new XdmInMemoryStore();
        var e = ElementWithMissingChild(source);
        var run = new XdmInMemoryStore();

        var act = () => OwnerReader.Required(e, e.Children[0], StorelessPolicy.RunCreated(run));

        act.Should().Throw<OwnerReadException>().Which.Should().BeAssignableTo<InvalidOperationException>();
    }

    [Fact]
    public async Task A_parameter_from_another_store_with_a_missing_child_fails_the_transformation()
    {
        var source = new XdmInMemoryStore();
        var e = ElementWithMissingChild(source);
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(
            "<xsl:stylesheet version='3.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'>"
            + "<xsl:output method='text'/><xsl:param name='p'/>"
            + "<xsl:template match='/'><xsl:try><xsl:value-of select='count($p/*)'/>"
            + "<xsl:catch>caught</xsl:catch></xsl:try></xsl:template></xsl:stylesheet>");
        transformer.SetParameter("p", e);

        var act = () => transformer.TransformAsync("<r/>");

        await act.Should().ThrowAsync<OwnerReadException>();
    }
}
