using System.Globalization;
using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// Unit tests of the internal owner reader and free-value helpers. They use members that are new
/// with them (OwnerReader, StorelessPolicy, FreeValues, XdmInMemoryStore.HasOpenTree and
/// TreeRangeCount), so no result before the change is claimed for them. The behaviour each one
/// pins is also covered by a test through public members (named on each test).
/// </summary>
public sealed class OwnerReaderUnitTests
{
    private static XdmAttribute MakeFree(XdmInMemoryStore store, string name)
    {
        using (FreeValues.OpenTree(store))
        {
            return FreeValues.Register(store, new XdmAttribute
            {
                Document = DocumentId.None,
                LocalName = name,
                Namespace = NamespaceId.None,
                Value = "1",
                Id = FreeValues.NextId(store),
                Parent = NodeId.None,
            });
        }
    }

    /// <summary>
    /// A node of a temporary tree of the destination keeps its namespace id: the tree and the run
    /// store are one owner. Public route: NodeOwnerReadTests.Temporary_tree_node_copied_into_run_store_keeps_namespace.
    /// </summary>
    [Fact]
    public void Map_namespace_keeps_id_for_temporary_tree_of_destination()
    {
        var store = new XdmInMemoryStore();
        var ns = store.InternNamespace("urn:owner-map:" + Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture));
        XdmElement element;
        using (store.TemporaryTree())
        {
            element = new XdmElement
            {
                StringValueResolver = store.StringValueResolver,
                Id = store.NextId(), Document = new DocumentId(1), Namespace = ns, Prefix = "q", LocalName = "e",
                Attributes = [], Children = [], NamespaceDeclarations = [], Parent = NodeId.None,
            };
            store.Register(element);
        }
        element.Store.Should().BeOfType<TemporaryTreeStore>("the precondition: a node of a temporary tree");

        OwnerReader.MapNamespace(element, ns, store, StorelessPolicy.RunCreated(store)).Should().Be(ns);
    }

    /// <summary>
    /// While a temporary tree is built (a variable body), a free value joins it: no new id range, a
    /// tree ordinal of its own. Public routes: FreeValueOwnerTests.Free_attributes_are_distinct_nodes
    /// and Free_attributes_have_a_document_order.
    /// </summary>
    [Fact]
    public void Free_attribute_in_variable_body_joins_open_tree()
    {
        var store = new XdmInMemoryStore();
        using (store.TemporaryTree())
        {
            var body = new XdmText { Id = store.NextId(), Document = new DocumentId(1), Value = "v" };
            store.Register(body);
            store.HasOpenTree.Should().BeTrue();
            var ranges = store.TreeRangeCount;

            var first = MakeFree(store, "a");
            var second = MakeFree(store, "b");

            first.Store.Should().BeOfType<TemporaryTreeStore>().And.BeSameAs(body.Store);
            second.Store.Should().BeSameAs(body.Store);
            first.Id.Should().NotBe(second.Id);
            first.TreeOrdinal.Should().NotBe(second.TreeOrdinal);
            first.TreeOrdinal.Should().NotBe(body.TreeOrdinal);
            store.TreeRangeCount.Should().Be(ranges, "a value in the open tree adds no id range");
            store.GetNode(first.Id).Should().BeSameAs(first);
        }
    }

    /// <summary>
    /// With no tree open, a free value gets a temporary tree of its own: one id range, freed with it.
    /// Public route: FreeValueOwnerTests.Free_attributes_from_function_calls_are_distinct_nodes,
    /// which does not show which form the value takes.
    /// </summary>
    [Fact]
    public void Free_attribute_outside_tree_gets_own_tree()
    {
        var store = new XdmInMemoryStore();
        store.HasOpenTree.Should().BeFalse();
        var ranges = store.TreeRangeCount;

        var first = MakeFree(store, "a");
        var second = MakeFree(store, "b");

        first.Store.Should().BeOfType<TemporaryTreeStore>();
        second.Store.Should().BeOfType<TemporaryTreeStore>().And.NotBeSameAs(first.Store);
        store.HasOpenTree.Should().BeFalse();
        store.TreeRangeCount.Should().Be(ranges + 2);
        store.GetNode(first.Id).Should().BeSameAs(first);
        store.GetAllNodes().Should().BeEmpty("each value is in a tree of its own, not in the run store's nodes");
    }
}
