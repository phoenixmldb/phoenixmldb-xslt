using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery;

namespace PhoenixmlDb.Xslt.Engine;

/// <summary>
/// Gives a parentless value node the engine makes (an attribute xsl:attribute adds to a sequence, a
/// copy of an attribute for a sequence) an owner: an id of the run store, a tree ordinal of its own,
/// and a store. Such a node had no store and no id, so a reader of its namespace id read it in some
/// other store, and two of them had the same identity key.
/// </summary>
/// <remarks>
/// <para>
/// A node is registered in the temporary tree being built when one is open (a variable body, a
/// group member): no new scope and no new id range, and the value keeps that tree as long as it
/// lives. With no tree open it gets a temporary tree of its own, freed with it.
/// </para>
/// <para>
/// Use: <c>using (FreeValues.OpenTree(store)) { var n = new XdmAttribute { Id = FreeValues.NextId(store), ... }; FreeValues.Register(store, n); }</c>
/// with nothing between the id and the registration that could build or close a tree. A parentless
/// node is the root of a tree of one node, so each gets a construction ordinal of its own.
/// </para>
/// </remarks>
internal static class FreeValues
{
    /// <summary>
    /// A temporary tree for one value when <paramref name="store"/> has none open; nothing (a scope
    /// whose disposal does nothing) when one is open or there is no store.
    /// </summary>
    internal static XdmInMemoryStore.TemporaryTreeScope OpenTree(XdmInMemoryStore? store)
        => store is null || store.HasOpenTree ? default : store.TemporaryTree();

    /// <summary>A new id of <paramref name="store"/>; <see cref="NodeId.None"/> with no store, as before.</summary>
    internal static NodeId NextId(XdmInMemoryStore? store)
        => store?.NextId() ?? NodeId.None;

    /// <summary>
    /// Registers <paramref name="node"/>, made with an id from <see cref="NextId"/> inside
    /// <see cref="OpenTree"/>, in the open temporary tree, with a tree ordinal of its own. With no
    /// store the node stays as it was made.
    /// </summary>
    internal static T Register<T>(XdmInMemoryStore? store, T node) where T : XdmNode
    {
        ArgumentNullException.ThrowIfNull(node);
        if (store is null)
            return node;
        node.TreeOrdinal = TreeOrdinalAllocator.NextConstructionOrdinal();
        store.Register(node);
        return node;
    }
}
