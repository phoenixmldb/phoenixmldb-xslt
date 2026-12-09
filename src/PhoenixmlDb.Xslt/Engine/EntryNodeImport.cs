using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;

namespace PhoenixmlDb.Xslt.Engine;

/// <summary>
/// Gives a transformation its own copy of a node of another store that it is given at the start: a
/// stylesheet parameter, the global or initial context item, an initial template or tunnel parameter,
/// an initial function argument (BUGS.md #124). The transformation reads what a node names (its
/// parent, children, attributes) in the run store, where the ids of a node of another store name other
/// nodes or none.
/// </summary>
/// <remarks>
/// <para>
/// The whole tree of such a node, from its root, is copied into the run store once per run, and the
/// node is given as its copy in that tree. Two values from one tree are nodes of one copy, so their
/// identity, their document order and their ancestors are as in the original tree.
/// </para>
/// <para>
/// A copy is a new node: <c>is</c> between it and the caller's node is false. A node of the run store,
/// of one of its temporary trees, or with no store is given as it is.
/// </para>
/// </remarks>
internal sealed class EntryNodeImport
{
    private readonly XdmInMemoryStore _run;
    private readonly StorelessPolicy _storeless;

    // Per source tree: its owner store and its root id, to the copy of the root and the copy id of each node.
    private readonly Dictionary<(IXdmNodeStore Owner, NodeId Root), (XdmNode RootCopy, Dictionary<NodeId, NodeId> Ids)> _trees = new();

    // Per node of a copy in the run store: the root of the tree it copies (a node with a store) and the id of
    // the node it copies in that store.
    private readonly Dictionary<NodeId, (XdmNode Root, NodeId Id)> _originals = new();

    /// <summary>
    /// The node of the caller's tree that <paramref name="node"/> is the copy of, when it is a node of a
    /// copy this import made; null for any other node (a node the run built, also by copying a node of
    /// a copy, is not one of them). A node of the copy that the run returns is given back as the node it
    /// copies, so the caller gets its own node.
    /// </summary>
    internal XdmNode? OriginalOf(XdmNode node)
    {
        ArgumentNullException.ThrowIfNull(node);
        if (!ReferenceEquals(OwnerReader.LogicalOwner(node.Store), _run)
            || !_originals.TryGetValue(node.Id, out var original))
            return null;
        return OwnerReader.Related(original.Root, original.Id, _storeless);
    }

    internal EntryNodeImport(XdmInMemoryStore run)
    {
        ArgumentNullException.ThrowIfNull(run);
        _run = run;
        _storeless = StorelessPolicy.RunCreated(run);
    }

    /// <summary>
    /// <paramref name="value"/> with each node of another store replaced by its copy in the run store,
    /// also in sequences, arrays and map values. The same object when there is no such node.
    /// </summary>
    internal object? Import(object? value)
    {
        switch (value)
        {
            case XdmNode node:
                return ImportNode(node);
            case object?[] items:
            {
                object?[]? rebuilt = null;
                for (var i = 0; i < items.Length; i++)
                {
                    var one = Import(items[i]);
                    if (!ReferenceEquals(one, items[i]))
                        (rebuilt ??= (object?[])items.Clone())[i] = one;
                }
                return rebuilt ?? items;
            }
            case List<object?> array:
            {
                List<object?>? rebuilt = null;
                for (var i = 0; i < array.Count; i++)
                {
                    var one = Import(array[i]);
                    if (!ReferenceEquals(one, array[i]))
                        (rebuilt ??= new List<object?>(array))[i] = one;
                }
                return rebuilt ?? array;
            }
            case IDictionary<object, object?> map:
            {
                List<KeyValuePair<object, object?>>? entries = null;
                var changed = false;
                foreach (var entry in map)
                {
                    var one = Import(entry.Value);
                    changed |= !ReferenceEquals(one, entry.Value);
                    (entries ??= new List<KeyValuePair<object, object?>>(map.Count)).Add(new(entry.Key, one));
                }
                if (!changed)
                    return map;
                // Keys are atomic values: only the values change. The order of the entries is kept.
                var rebuilt = new OrderedXdmMap(XdmMapKeyComparer.Instance);
                foreach (var entry in entries!)
                    rebuilt[entry.Key] = entry.Value;
                return rebuilt;
            }
            default:
                return value;
        }
    }

    private XdmNode ImportNode(XdmNode node)
    {
        // A node with no store keeps the policy it has everywhere else (RunCreated).
        if (node.Store is not { } store)
            return node;
        var owner = OwnerReader.LogicalOwner(store)!;
        if (ReferenceEquals(owner, _run))
            return node;

        var root = node;
        while (OwnerReader.ParentOf(root, _storeless) is { } parent)
            root = parent;

        var key = (owner, root.Id);
        if (!_trees.TryGetValue(key, out var tree))
        {
            var ids = new Dictionary<NodeId, NodeId>();
            var rootCopy = SnapshotHelper.DeepCopyItems(root, _run, ids) as XdmNode
                ?? throw new OwnerReadException(
                    $"Node {root.Id.Value} of a {store.GetType().Name} could not be copied into the transformation's store.");
            SnapshotHelper.GiveCopyItsBaseUri(root, rootCopy, new CopyBaseUris(null, null));
            KeepElementBaseUris(root, rootCopy, ids);
            tree = (rootCopy, ids);
            _trees[key] = tree;
            // Each copy, back to the node it copies: a node of the copy that the run returns is that node. Only
            // a root with a store is read again; a node of a tree with no store comes back as the copy.
            if (root.Store != null)
                foreach (var (originalId, copyOfIt) in ids)
                    _originals[copyOfIt] = (root, originalId);
        }

        if (tree.Ids.TryGetValue(node.Id, out var copyId)
            && OwnerReader.Related(tree.RootCopy, copyId, _storeless) is { } copy)
            return copy;

        // A namespace node is not part of its element's copy: it is copied on its own, with no parent.
        if (node is XdmNamespace)
            return SnapshotHelper.DeepCopyItems(node, _run) as XdmNode ?? node;

        throw new OwnerReadException(
            $"Node {node.Id.Value} of a {store.GetType().Name} is not in the tree of its root {root.Id.Value}: it cannot be copied into the transformation's store.");
    }

    // The copy is the same tree in another store, so an element in it keeps the base URI the original
    // element was given (the copy of a whole tree is not a copy-of that leaves the tree).
    private void KeepElementBaseUris(XdmNode root, XdmNode rootCopy, Dictionary<NodeId, NodeId> ids)
    {
        foreach (var (sourceId, copyId) in ids)
        {
            if (OwnerReader.Related(root, sourceId, _storeless) is not XdmElement original
                || (original.BaseUri is null && original.CopySourceBaseUri is null))
                continue;
            if (OwnerReader.Related(rootCopy, copyId, _storeless) is XdmElement copy)
            {
                copy.BaseUri ??= original.BaseUri;
                copy.CopySourceBaseUri ??= original.CopySourceBaseUri;
            }
        }
    }
}

internal sealed partial class DefaultXsltExecutionContext
{
    private EntryNodeImport? _entryNodeImport;

    /// <summary>
    /// A value the transformation is given at the start, with each node of another store replaced by
    /// its copy in the run store (see <see cref="EntryNodeImport"/>). Unchanged with no run store.
    /// </summary>
    internal object? ImportEntryValue(object? value)
        => _nodeStore is { } store ? (_entryNodeImport ??= new EntryNodeImport(store)).Import(value) : value;

    /// <summary>
    /// The caller's node that <paramref name="node"/> is the entry copy of (see
    /// <see cref="EntryNodeImport.OriginalOf"/>); null for any other node.
    /// </summary>
    internal XdmNode? OriginalOfEntryCopy(XdmNode node) => _entryNodeImport?.OriginalOf(node);

    private Dictionary<QName, object?>? _externalParameterValues;

    /// <summary>
    /// The value of the stylesheet parameter <paramref name="name"/> that the caller supplied as
    /// <paramref name="supplied"/>, as the run reads it: a node wrapped for transport, or a .NET XML node,
    /// re-parsed into the run store, and a node of another store copied (<see cref="ImportEntryValue"/>).
    /// Made once per name, so that a global that reads the parameter before it is bound and the bound
    /// parameter see the same nodes.
    /// </summary>
    internal object? ExternalParameterValue(QName name, object? supplied)
    {
        _externalParameterValues ??= new Dictionary<QName, object?>();
        if (!_externalParameterValues.TryGetValue(name, out var value))
        {
            value = ImportEntryValue(XsltTransformEngine.UnwrapCrossStoreValue(supplied, _nodeStore));
            _externalParameterValues[name] = value;
        }
        return value;
    }

    private Dictionary<QName, object?>? _boundExternalParameters;

    /// <summary>
    /// The value the stylesheet parameter <paramref name="name"/> takes from the value the caller supplied
    /// (XSLT 3.0 §9.5): <see cref="ExternalParameterValue"/>, converted to <paramref name="asType"/> by the
    /// rules a parameter's <c>select</c> value follows (an xs:untypedAtomic is cast; no other value is
    /// cast), then checked against it. A value that cannot be converted, or a sequence of the wrong
    /// length, is XTTE0590; when the cast raised another error, that error is the inner exception.
    /// Made once per name: the global initialization and the parameter binding read one value.
    /// </summary>
    internal object? BoundExternalParameter(QName name, object? supplied, PhoenixmlDb.XQuery.Ast.XdmSequenceType? asType)
    {
        _boundExternalParameters ??= new Dictionary<QName, object?>();
        if (_boundExternalParameters.TryGetValue(name, out var bound))
            return bound;
        var value = ExternalParameterValue(name, supplied);
        if (asType != null)
        {
            try
            {
                value = CastToDeclaredSchemaType(CoerceGlobalSelectValue(value, asType), asType);
            }
            catch (Exception e) when (e is XsltException or XQueryRuntimeException
                && (e as XsltException)?.ErrorCode != "XTTE0590")
            {
                throw Error($"XTTE0590: Parameter ${name.LocalName} requires {asType}: the supplied value cannot be converted", e);
            }
            CheckGlobalSelectValue(value, asType, name, isParam: true);
            ValidateValueMatchesType(value, asType, "XTTE0590", $"Parameter ${name.LocalName}");
        }
        _boundExternalParameters[name] = value;
        return value;
    }
}
