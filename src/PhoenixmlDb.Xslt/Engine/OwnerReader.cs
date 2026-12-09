using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;

namespace PhoenixmlDb.Xslt.Engine;

/// <summary>Where a node that has no store (<see cref="XdmNode.Store"/> null) has its relations read.</summary>
internal enum StorelessKind
{
    /// <summary>Through the resolver a pattern context was given (<c>XsltContext.NodeResolver</c>): nodes only.</summary>
    HostResolver,

    /// <summary>In the run store: a value the engine made and left without a store.</summary>
    RunCreated,

    /// <summary>Through the node provider of the XPath evaluation that met the node.</summary>
    QueryProvider,
}

/// <summary>
/// What a caller reads in for a node that has no store. Each reader of relations takes one; a node
/// that has a store is always read in its own store, whatever the policy.
/// </summary>
internal readonly struct StorelessPolicy
{
    private StorelessPolicy(StorelessKind kind, Func<NodeId, XdmNode?>? resolver, XdmInMemoryStore? runStore,
        QueryExecutionContext? query)
    {
        Kind = kind;
        Resolver = resolver;
        RunStore = runStore;
        Query = query;
    }

    internal StorelessKind Kind { get; }

    internal Func<NodeId, XdmNode?>? Resolver { get; }

    internal XdmInMemoryStore? RunStore { get; }

    internal QueryExecutionContext? Query { get; }

    /// <summary>Reads a storeless node's relations through a host's resolver, as pattern matching always did.</summary>
    internal static StorelessPolicy HostResolver(Func<NodeId, XdmNode?>? resolver)
        => new(StorelessKind.HostResolver, resolver, null, null);

    /// <summary>Reads a storeless node's relations and namespace ids in the run store, as before.</summary>
    internal static StorelessPolicy RunCreated(XdmInMemoryStore? runStore)
        => new(StorelessKind.RunCreated, null, runStore, null);

    /// <summary>Reads a storeless node's relations through the evaluation's node provider.</summary>
    internal static StorelessPolicy QueryProvider(QueryExecutionContext query)
        => new(StorelessKind.QueryProvider, null, null, query);
}

/// <summary>
/// The store in which the ids a node names (its parent, children and attributes) and its namespace
/// ids are read: the node's own store when it has one, else what the caller's
/// <see cref="StorelessPolicy"/> names. Made from a node, never from an id: an id alone does not say
/// which store gave it.
/// </summary>
internal readonly struct NodeOwner
{
    private readonly XdmNode _node;
    private readonly IXdmNodeStore? _store;
    private readonly StorelessPolicy _storeless;

    private NodeOwner(XdmNode node, StorelessPolicy storeless)
    {
        _node = node;
        _store = node.Store;
        _storeless = storeless;
    }

    internal static NodeOwner Of(XdmNode node, StorelessPolicy storeless)
    {
        ArgumentNullException.ThrowIfNull(node);
        return new NodeOwner(node, storeless);
    }

    /// <summary>
    /// The node with <paramref name="id"/>, read in the node's own store; for a node with no store,
    /// where the policy says. Null when that store has no such node: no other store is asked.
    /// </summary>
    internal XdmNode? Node(NodeId id)
    {
        if (id == NodeId.None)
            return null;
        if (_store is { } store)
            return store.GetNode(id);
        return _storeless.Kind switch
        {
            StorelessKind.HostResolver => _storeless.Resolver?.Invoke(id),
            StorelessKind.RunCreated => _storeless.RunStore?.GetNode(id),
            StorelessKind.QueryProvider => _storeless.Query?.LoadNode(_node, id),
            _ => null,
        };
    }

    /// <summary>
    /// The URI of the namespace id <paramref name="id"/> as the node's own store gives it ("" for no
    /// namespace); for a node with no store, the run store's under <see cref="StorelessKind.RunCreated"/>.
    /// Null when the store has no such id.
    /// </summary>
    internal string? NamespaceUri(NamespaceId id)
    {
        if (id == NamespaceId.None)
            return string.Empty;
        if (_store is { } store)
            return store.GetNamespaceUri(id);
        return _storeless.Kind == StorelessKind.RunCreated ? _storeless.RunStore?.GetNamespaceUri(id) : null;
    }
}

/// <summary>
/// Reads what a node names by id (its parent, children, attributes, namespace ids) in the node's own
/// store (BUGS.md #124). Ids and namespace ids are given per store, so the same id names different
/// nodes, and the same namespace id different URIs, in two stores; a read in the run store of an id a
/// node of another store holds gave another node or another URI. A temporary tree and the run store
/// that gives its ids are one owner (<see cref="LogicalOwner"/>).
/// </summary>
internal static class OwnerReader
{
    /// <summary>The store that gives <paramref name="store"/>'s ids and namespace ids: a temporary tree's main store.</summary>
    internal static IXdmNodeStore? LogicalOwner(IXdmNodeStore? store)
        => store is TemporaryTreeStore tree ? tree.Main : store;

    /// <summary>The node with <paramref name="id"/> that <paramref name="from"/> names, or null (see <see cref="NodeOwner.Node"/>).</summary>
    internal static XdmNode? Related(XdmNode from, NodeId id, StorelessPolicy storeless)
        => NodeOwner.Of(from, storeless).Node(id);

    /// <summary>The parent of <paramref name="node"/>, read in its own store; null at a root or when that store has no such node.</summary>
    internal static XdmNode? ParentOf(XdmNode node, StorelessPolicy storeless)
    {
        ArgumentNullException.ThrowIfNull(node);
        return node.Parent is { } parentId && parentId != NodeId.None
            ? NodeOwner.Of(node, storeless).Node(parentId)
            : null;
    }

    /// <summary>The root of the tree of <paramref name="node"/>, read in its own store.</summary>
    internal static XdmNode RootOf(XdmNode node, StorelessPolicy storeless)
    {
        ArgumentNullException.ThrowIfNull(node);
        var root = node;
        while (ParentOf(root, storeless) is { } parent)
            root = parent;
        return root;
    }

    /// <summary>
    /// The node with <paramref name="id"/> that <paramref name="from"/> lists as its content (a child
    /// or an attribute), for a copy. A copy that left out a node its source names would be a wrong
    /// copy, so an id its store does not have is an error.
    /// </summary>
    internal static XdmNode Required(XdmNode from, NodeId id, StorelessPolicy storeless)
        => NodeOwner.Of(from, storeless).Node(id)
            ?? throw new OwnerReadException(
                $"Node {id.Value} that node {from.Id.Value} names is not in that node's store: the copy cannot be made.");

    /// <summary>
    /// The attributes of <paramref name="element"/>, read in its own store, for a copy. For a node
    /// read in the run store (or one with no store) an id the store does not have is skipped, as
    /// before; for a node of another store it is an error (see <see cref="Required"/>).
    /// </summary>
    internal static List<XdmAttribute> AttributesOf(XdmElement element, StorelessPolicy storeless)
    {
        ArgumentNullException.ThrowIfNull(element);
        var owner = NodeOwner.Of(element, storeless);
        var skipMissing = ReadsInRunStore(element, storeless);
        var attributes = new List<XdmAttribute>(element.Attributes.Count);
        foreach (var id in element.Attributes)
        {
            if (owner.Node(id) is XdmAttribute attribute)
                attributes.Add(attribute);
            else if (!skipMissing)
                throw new OwnerReadException(
                    $"Node {id.Value} that element {element.Id.Value} lists as an attribute is not an attribute in that element's store: the copy cannot be made.");
        }
        return attributes;
    }

    /// <summary>
    /// The children of <paramref name="node"/> (a document or an element), read in its own store,
    /// for a copy. For a node read in the run store (or one with no store) an id the store does not
    /// have is skipped, as before; for a node of another store it is an error (see <see cref="Required"/>).
    /// </summary>
    internal static List<XdmNode> ChildrenOf(XdmNode node, StorelessPolicy storeless)
    {
        ArgumentNullException.ThrowIfNull(node);
        IReadOnlyList<NodeId> childIds = node switch
        {
            XdmDocument doc => doc.Children,
            XdmElement elem => elem.Children,
            _ => (IReadOnlyList<NodeId>)[]
        };
        var owner = NodeOwner.Of(node, storeless);
        var skipMissing = ReadsInRunStore(node, storeless);
        var children = new List<XdmNode>(childIds.Count);
        for (var i = 0; i < childIds.Count; i++)
        {
            if (owner.Node(childIds[i]) is { } child)
                children.Add(child);
            else if (!skipMissing)
                throw new OwnerReadException(
                    $"Node {childIds[i].Value} that node {node.Id.Value} names is not in that node's store: the copy cannot be made.");
        }
        return children;
    }

    /// <summary>True for a node with no store, or one read in the policy's run store or its temporary trees.</summary>
    private static bool ReadsInRunStore(XdmNode node, StorelessPolicy storeless)
        => node.Store is null || (storeless.RunStore is { } runStore && ReadsIn(node, runStore, storeless));

    /// <summary>The URI of <paramref name="node"/>'s namespace id <paramref name="id"/>, read in its own store ("" for none).</summary>
    internal static string? UriOf(XdmNode node, NamespaceId id, StorelessPolicy storeless)
        => NodeOwner.Of(node, storeless).NamespaceUri(id);

    /// <summary>
    /// The URI of <paramref name="node"/>'s namespace id <paramref name="id"/> for a copy written to
    /// the output ("" for none), read in the node's own store. A node read in the run store (or one
    /// with no store) gets "" for an id the store does not have, as before. A node of another store
    /// whose store does not have the id is an error: the copy would carry another namespace.
    /// </summary>
    internal static string CopiedUri(XdmNode node, NamespaceId id, XdmInMemoryStore? runStore)
    {
        ArgumentNullException.ThrowIfNull(node);
        var storeless = StorelessPolicy.RunCreated(runStore);
        if (UriOf(node, id, storeless) is { } uri)
            return uri;
        if (node.Store is null || (runStore is not null && ReadsIn(node, runStore, storeless)))
            return string.Empty;
        throw new OwnerReadException(
            $"Namespace id {id.Value} of node {node.Id.Value} is not in that node's store: the copy cannot be made.");
    }

    /// <summary>
    /// The id in <paramref name="destination"/> of the namespace that <paramref name="source"/>'s id
    /// <paramref name="id"/> names. The same id when the source is read in the destination itself
    /// (a node of the run store or of one of its temporary trees); otherwise the URI is read in the
    /// source's store and interned in the destination. A URI the source's store does not have is an
    /// error: a copy would carry another namespace.
    /// </summary>
    internal static NamespaceId MapNamespace(XdmNode source, NamespaceId id, XdmInMemoryStore destination, StorelessPolicy storeless)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        if (id == NamespaceId.None || ReadsIn(source, destination, storeless))
            return id;
        var uri = UriOf(source, id, storeless)
            ?? throw new OwnerReadException(
                $"Namespace id {id.Value} of node {source.Id.Value} is not in that node's store: the copy cannot be made.");
        return destination.InternNamespace(uri);
    }

    /// <summary><paramref name="binding"/> with its namespace id mapped as <see cref="MapNamespace"/> does.</summary>
    internal static NamespaceBinding MapBinding(XdmNode source, NamespaceBinding binding, XdmInMemoryStore destination, StorelessPolicy storeless)
    {
        var mapped = MapNamespace(source, binding.Namespace, destination, storeless);
        return mapped == binding.Namespace ? binding : new NamespaceBinding(binding.Prefix, mapped);
    }

    /// <summary>
    /// <paramref name="source"/>'s namespace declarations with their ids mapped as
    /// <see cref="MapNamespace"/> does: the same list when the source is read in the destination.
    /// </summary>
    internal static IReadOnlyList<NamespaceBinding> MapDeclarations(XdmNode source, IReadOnlyList<NamespaceBinding> declarations,
        XdmInMemoryStore destination, StorelessPolicy storeless)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        if (declarations.Count == 0 || ReadsIn(source, destination, storeless))
            return declarations;
        var mapped = new NamespaceBinding[declarations.Count];
        for (var i = 0; i < mapped.Length; i++)
            mapped[i] = MapBinding(source, declarations[i], destination, storeless);
        return mapped;
    }

    // Whether source's ids are read in destination: its own store is destination or one of
    // destination's temporary trees, or it has none and the policy reads in destination.
    private static bool ReadsIn(XdmNode source, XdmInMemoryStore destination, StorelessPolicy storeless)
        => source.Store is { } store
            ? ReferenceEquals(LogicalOwner(store), destination)
            : storeless.Kind == StorelessKind.RunCreated && ReferenceEquals(storeless.RunStore, destination);
}

/// <summary>
/// A node of another store names an id or a namespace id that its store does not have, so the read
/// or copy cannot be made. It is an engine fault, not a dynamic error of the stylesheet: no catch
/// that turns an error into "no match", an empty result or a dropped message, and no xsl:catch, may
/// take it.
/// </summary>
internal sealed class OwnerReadException : InvalidOperationException
{
    public OwnerReadException() { }

    public OwnerReadException(string message) : base(message) { }

    public OwnerReadException(string message, Exception innerException) : base(message, innerException) { }
}
