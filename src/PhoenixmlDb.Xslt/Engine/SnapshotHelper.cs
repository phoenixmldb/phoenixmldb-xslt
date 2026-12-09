using System.Globalization;
using System.Numerics;
using System.Text;
using System.Xml;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xdm.Serialization;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.Xslt.Ast;
using PhoenixmlDb.Xslt.Engine.Streamability;
// XPath 4.0 ordered map: insertion-order iteration as a structural guarantee.
// xslt keeps its existing default key-equality (pass EqualityComparer<object>.Default
// at each construction site) — this change is about iteration order only.
using OrderedXdmMap = PhoenixmlDb.XQuery.Execution.OrderedXdmMap;

namespace PhoenixmlDb.Xslt.Engine;

/// <summary>
/// What a call of fn:copy-of or fn:snapshot needs to give its top-level copies their base URI: the
/// node provider to compute the base URI of an original, and the static base URI of the call.
/// </summary>
internal readonly record struct CopyBaseUris(PhoenixmlDb.XQuery.INodeProvider? Provider, string? StaticBaseUri);

/// <summary>
/// Helper class for fn:snapshot implementation. Creates pruned deep copies of nodes.
/// </summary>
internal static class SnapshotHelper
{
    /// <summary>
    /// The base URI of a top-level copy (XSLT 3.0 §11.9.2, which fn:copy-of follows): the base URI
    /// of a node is copied; an element with an xml:base attribute takes it, resolved against the
    /// base URI of the call. A copy with no parent had none, so base-uri() of it, and of every node
    /// in it, was empty. A copy attached to a new parent later inherits that parent's, as before.
    /// </summary>
    internal static void GiveCopyItsBaseUri(XdmNode original, XdmNode? copy, CopyBaseUris baseUris)
    {
        switch (copy)
        {
            case XdmElement element when original is XdmElement source:
                if (HasXmlBase(source, element.Store as XdmInMemoryStore))
                    element.BaseUri = baseUris.StaticBaseUri;
                else
                    element.CopySourceBaseUri = BaseUriOf(source, baseUris);
                break;
            case XdmDocument document when original is XdmDocument:
                // The base URI, not the document URI: a copied document node has none.
                document.BaseUri = BaseUriOf(original, baseUris);
                break;
        }
    }

    private static string? BaseUriOf(XdmNode node, CopyBaseUris baseUris)
        => PhoenixmlDb.XQuery.Functions.BaseUriFunction.ComputeBaseUri(node, baseUris.Provider);

    private static bool HasXmlBase(XdmElement element, XdmInMemoryStore? store)
    {
        if (store is null)
            return false;
        // The original's attributes are read in its own store, not in the store of the copy.
        var owner = NodeOwner.Of(element, StorelessPolicy.RunCreated(store));
        foreach (var attributeId in element.Attributes)
            if (owner.Node(attributeId) is XdmAttribute { LocalName: "base" } attribute
                && attribute.Namespace == NamespaceId.Xml)
                return true;
        return false;
    }

    /// <summary>
    /// Whether the copies being made drop their type annotations (validation="strip"). A copy
    /// made by fn:copy-of or fn:snapshot keeps them, as validation="preserve" does (XSLT 3.0
    /// §11.9.2, §20.4.2); they were always dropped, so a copy of a validated tree was untyped and
    /// a copy of a nilled element was not nilled.
    /// </summary>
    [ThreadStatic] private static bool t_stripAnnotations;

    private static bool Keep => !t_stripAnnotations;

    /// <summary>What a copy keeps of the annotations of the node it copies.</summary>
    private static void Remember(XdmNode original, XdmNode copy, XdmInMemoryStore store)
    {
        if (Keep)
            CopyAnnotationMarks(original, copy, store);
    }

    /// <summary>The nilled mark and the annotating store of a node, given to its copy.</summary>
    internal static void CopyAnnotationMarks(XdmNode original, XdmNode copy, XdmInMemoryStore store)
    {
        if (original is XdmElement source && copy is XdmElement clone
            && PhoenixmlDb.XQuery.Execution.TypeCastHelper.NilledElements.TryGetValue(source, out _))
            PhoenixmlDb.XQuery.Execution.TypeCastHelper.NilledElements.AddOrUpdate(clone, clone);
        if (PhoenixmlDb.XQuery.Execution.TypeCastHelper.AnnotatingStores.TryGetValue(original, out _))
            PhoenixmlDb.XQuery.Execution.TypeCastHelper.AnnotatingStores.AddOrUpdate(copy, store);
    }

    /// <summary>
    /// Deep copy items without ancestor chains (for fn:copy-of).
    /// </summary>
    public static object? DeepCopyItems(object? input, XdmInMemoryStore store,
        Dictionary<NodeId, NodeId>? nodeMapping = null, bool stripAnnotations = false, CopyBaseUris? baseUris = null)
    {
        var saved = t_stripAnnotations;
        t_stripAnnotations = stripAnnotations;
        try
        {
            return DeepCopyItemsCore(input, store, nodeMapping, baseUris);
        }
        finally
        {
            t_stripAnnotations = saved;
        }
    }

    private static object? DeepCopyItemsCore(object? input, XdmInMemoryStore store,
        Dictionary<NodeId, NodeId>? nodeMapping, CopyBaseUris? baseUris)
    {
        if (input is null)
            return null;
        var docId = new DocumentId(1);

        XdmNode? CopyTop(XdmNode node)
        {
            var copy = DeepCopyNode(node, NodeId.None, docId, store, nodeMapping);
            if (baseUris is { } uris)
                GiveCopyItsBaseUri(node, copy, uris);
            return copy;
        }

        if (input is object?[] arr)
        {
            var results = new List<object?>();
            foreach (var item in arr)
            {
                if (item is XdmNode node)
                    results.Add(CopyTop(node));
                else if (item is not null)
                    results.Add(item);
            }
            return results.ToArray();
        }

        if (input is IEnumerable<object?> seq && input is not XdmNode)
        {
            var results = new List<object?>();
            foreach (var item in seq)
            {
                if (item is XdmNode node)
                    results.Add(CopyTop(node));
                else if (item is not null)
                    results.Add(item);
            }
            return results.ToArray();
        }

        if (input is XdmNode singleNode)
            return CopyTop(singleNode);

        return input;
    }

    public static async ValueTask<object?> ProcessSnapshotAsync(object? input, DefaultXsltExecutionContext context,
        CopyBaseUris? baseUris = null)
    {
        if (input is null)
            return null;

        // Ensure accumulators are computed for source nodes before snapshot
        if (context._stylesheet.Accumulators.Count > 0)
        {
            foreach (var accName in context._stylesheet.Accumulators.Keys)
                await context.EnsureAccumulatorsComputedForInputAsync(accName, input).ConfigureAwait(false);
        }

        var nodeMapping = new Dictionary<NodeId, NodeId>();

        if (input is object?[] arr)
        {
            var results = new List<object?>();
            foreach (var item in arr)
            {
                if (item is not null)
                    results.Add(SnapshotItem(item, context, nodeMapping, baseUris));
            }
            context.CopyAccumulatorValues(nodeMapping);
            return results.ToArray();
        }

        var result = SnapshotItem(input, context, nodeMapping, baseUris);
        context.CopyAccumulatorValues(nodeMapping);
        return result;
    }

    public static object? SnapshotItem(object item, DefaultXsltExecutionContext context,
        Dictionary<NodeId, NodeId>? nodeMapping = null, CopyBaseUris? baseUris = null)
    {
        if (item is not XdmNode node)
            return item; // Non-node items pass through unchanged

        var store = context._nodeStore;
        if (store is null)
            return item;

        var docId = new DocumentId(1);
        // The originals are read in their own store, which need not be the store the copies go to.
        var storeless = StorelessPolicy.RunCreated(store);

        // Build the ancestor chain from root to the target node
        var ancestors = new List<XdmNode>();
        var current = node;
        while (OwnerReader.ParentOf(current, storeless) is { } parent)
        {
            ancestors.Add(parent);
            current = parent;
        }
        ancestors.Reverse(); // Now: root → ... → parent of target

        // Case 1: Document node — deep copy the entire document
        // Case 2: Orphan node (no parent) — deep copy just the node
        if (node is XdmDocument || ancestors.Count == 0)
        {
            var copy = DeepCopyNode(node, NodeId.None, docId, store, nodeMapping);
            if (baseUris is { } uris)
                GiveCopyItsBaseUri(node, copy, uris);
            return copy;
        }

        // Case 3: Node with ancestors — create pruned tree
        XdmNode? previousCopy = null;
        NodeId previousCopyId = NodeId.None;

        foreach (var ancestor in ancestors)
        {
            if (ancestor is XdmDocument ancestorDoc)
            {
                var newDocId = store.NextId();
                nodeMapping?.TryAdd(ancestorDoc.Id, newDocId);
                var newDoc = new XdmDocument
                {
                    StringValueResolver = store.StringValueResolver,
                    Id = newDocId,
                    Document = docId,
                    Parent = NodeId.None,
                    DocumentUri = null, // Snapshot docs lose their URI
                    // ...but not their base URI: each ancestor of a snapshot has the base URI of
                    // the original (XSLT 3.0 §18.4), and the nodes under it inherit it. It had none,
                    // so base-uri(snapshot(.)) was empty where no ancestor had an absolute xml:base.
                    BaseUri = baseUris is { } uris ? BaseUriOf(ancestorDoc, uris) : null,
                    Children = [] // Will be updated via LinkChild
                };
                store.Register(newDoc);
                previousCopy = newDoc;
                previousCopyId = newDocId;
            }
            else if (ancestor is XdmElement ancestorElem)
            {
                var newElemId = store.NextId();
                nodeMapping?.TryAdd(ancestorElem.Id, newElemId);

                // Copy attributes
                var newAttrIds = new List<NodeId>();
                foreach (var origAttr in OwnerReader.AttributesOf(ancestorElem, storeless))
                {
                    var newAttrId = store.NextId();
                    nodeMapping?.TryAdd(origAttr.Id, newAttrId);
                    var newAttr = new XdmAttribute
                    {
                        Id = newAttrId,
                        Document = docId,
                        Parent = newElemId,
                        Namespace = OwnerReader.MapNamespace(origAttr, origAttr.Namespace, store, storeless),
                        LocalName = origAttr.LocalName,
                        Prefix = origAttr.Prefix,
                        Value = origAttr.Value,
                        TypeAnnotation = Keep ? origAttr.TypeAnnotation : Xdm.XdmTypeName.UntypedAtomic,
                        IsId = Keep && origAttr.IsId,
                        IsIdRef = Keep && origAttr.IsIdRef,
                    };
                    Remember(origAttr, newAttr, store);
                    store.Register(newAttr);
                    newAttrIds.Add(newAttrId);
                }

                var newElem = new XdmElement
                {
                    StringValueResolver = store.StringValueResolver,
                    Id = newElemId,
                    Document = docId,
                    Parent = previousCopyId,
                    Namespace = OwnerReader.MapNamespace(ancestorElem, ancestorElem.Namespace, store, storeless),
                    LocalName = ancestorElem.LocalName,
                    Prefix = ancestorElem.Prefix,
                    Attributes = newAttrIds,
                    Children = [], // Will be updated via LinkChild
                    NamespaceDeclarations = OwnerReader.MapDeclarations(ancestorElem, ancestorElem.NamespaceDeclarations, store, storeless),
                    TypeAnnotation = Keep ? ancestorElem.TypeAnnotation : Xdm.XdmTypeName.Untyped,
                    IsIdContent = Keep && ancestorElem.IsIdContent,
                };
                Remember(ancestorElem, newElem, store);
                store.Register(newElem);

                // Link previous level to this element
                LinkChild(previousCopy, newElemId, store);

                previousCopy = newElem;
                previousCopyId = newElemId;
            }
        }

        // An attribute or namespace target is not a child: the parent's copy already carries it
        // (ancestors are copied with their attributes and namespaces), so return THAT node and
        // give the parent no children. Copying the target again and linking it as a child gave
        // the parent copy a stray child, so the snapshot's root differed from the spec's
        // reference implementation for every attribute and namespace node (W3C snapshot-0102a,
        // visible once root() read the right focus).
        if (node is XdmAttribute targetAttr && previousCopy is XdmElement attrOwner)
        {
            // The copies carry this store's namespace ids: compare with the target's, mapped.
            var targetNamespace = OwnerReader.MapNamespace(targetAttr, targetAttr.Namespace, store, storeless);
            foreach (var attrId in attrOwner.Attributes)
            {
                if (store.GetNode(attrId) is XdmAttribute copied
                    && copied.LocalName == targetAttr.LocalName && copied.Namespace == targetNamespace)
                    return copied;
            }
        }
        if (node is XdmNamespace targetNs && previousCopy is XdmElement nsOwner)
        {
            var nsCopy = new XdmNamespace
            {
                Id = store.NextId(),
                Document = docId,
                Parent = nsOwner.Id,
                Prefix = targetNs.Prefix,
                Uri = targetNs.Uri,
            };
            store.Register(nsCopy);
            return nsCopy;
        }

        // Deep-copy the target node and attach it to the last ancestor copy
        var targetCopy = DeepCopyNode(node, previousCopyId, docId, store, nodeMapping);

        // Link the target copy to the last ancestor
        if (targetCopy is not null)
            LinkChild(previousCopy, targetCopy.Id, store);

        // Compute string values for ancestor chain
        if (targetCopy is not null)
            ComputeAncestorStringValues(previousCopy, targetCopy, store);

        return targetCopy;
    }

    private static void LinkChild(XdmNode? parent, NodeId childId, XdmInMemoryStore store)
    {
        if (parent is XdmDocument doc)
        {
            var newDoc = new XdmDocument
            {
                StringValueResolver = store.StringValueResolver,
                Id = doc.Id,
                Document = doc.Document,
                Parent = doc.Parent,
                DocumentUri = doc.DocumentUri,
                BaseUri = doc.BaseUri,
                DocumentElement = childId,
                Children = [childId],
                DocumentElementLocalName = (store.GetNode(childId) as XdmElement)?.LocalName
            };
            store.Register(newDoc);
        }
        else if (parent is XdmElement elem)
        {
            var newElem = new XdmElement
            {
                StringValueResolver = store.StringValueResolver,
                Id = elem.Id,
                Document = elem.Document,
                Parent = elem.Parent,
                Namespace = elem.Namespace,
                LocalName = elem.LocalName,
                Prefix = elem.Prefix,
                Attributes = elem.Attributes,
                Children = [childId],
                NamespaceDeclarations = elem.NamespaceDeclarations,
                TypeAnnotation = elem.TypeAnnotation,
                IsIdContent = elem.IsIdContent,
            };
            Remember(elem, newElem, store);
            // Recompute string value after adding child
            var child = store.GetNode(childId);
            newElem._stringValue = child?.StringValue ?? elem.StringValue;
            store.Register(newElem);
        }
    }

    private static void ComputeAncestorStringValues(XdmNode? lastAncestorCopy, XdmNode targetCopy, XdmInMemoryStore store)
    {
        var targetStringValue = targetCopy.StringValue;
        var current = lastAncestorCopy;
        while (current is not null)
        {
            if (current is XdmElement e)
                e._stringValue = targetStringValue;
            else if (current is XdmDocument d)
                d._stringValue = targetStringValue;

            if (current.Parent is { } pid && pid != NodeId.None)
                current = store.GetNode(pid);
            else
                break;
        }
    }

    private static XdmNode? DeepCopyNode(XdmNode node, NodeId parentId, DocumentId docId,
        XdmInMemoryStore store, Dictionary<NodeId, NodeId>? nodeMapping = null)
    {
        // The original's children and attributes are read in its own store, and its namespace ids
        // are given this store's ids for the same URIs.
        var storeless = StorelessPolicy.RunCreated(store);
        switch (node)
        {
            case XdmDocument doc:
            {
                var newId = store.NextId();
                nodeMapping?.TryAdd(doc.Id, newId);
                var childIds = new List<NodeId>();
                NodeId? docElemId = null;

                foreach (var childId in doc.Children)
                {
                    var copy = DeepCopyNode(OwnerReader.Required(doc, childId, storeless), newId, docId, store, nodeMapping);
                    if (copy is not null)
                    {
                        childIds.Add(copy.Id);
                        if (copy is XdmElement && docElemId is null)
                            docElemId = copy.Id;
                    }
                }

                var newDoc = new XdmDocument
                {
                    StringValueResolver = store.StringValueResolver,
                    Id = newId,
                    Document = docId,
                    Parent = NodeId.None,
                    DocumentUri = null,
                    DocumentElement = docElemId,
                    Children = childIds,
                    DocumentElementLocalName = docElemId.HasValue ? (store.GetNode(docElemId.Value) as XdmElement)?.LocalName : null
                };
                newDoc._stringValue = doc.StringValue;
                store.Register(newDoc);
                return newDoc;
            }

            case XdmElement elem:
            {
                var newId = store.NextId();
                nodeMapping?.TryAdd(elem.Id, newId);

                // Copy attributes
                var newAttrIds = new List<NodeId>();
                foreach (var origAttr in OwnerReader.AttributesOf(elem, storeless))
                {
                    var newAttrId = store.NextId();
                    nodeMapping?.TryAdd(origAttr.Id, newAttrId);
                    var newAttr = new XdmAttribute
                    {
                        Id = newAttrId,
                        Document = docId,
                        Parent = newId,
                        Namespace = OwnerReader.MapNamespace(origAttr, origAttr.Namespace, store, storeless),
                        LocalName = origAttr.LocalName,
                        Prefix = origAttr.Prefix,
                        Value = origAttr.Value,
                        TypeAnnotation = Keep ? origAttr.TypeAnnotation : Xdm.XdmTypeName.UntypedAtomic,
                        IsId = Keep && origAttr.IsId,
                        IsIdRef = Keep && origAttr.IsIdRef,
                    };
                    Remember(origAttr, newAttr, store);
                    store.Register(newAttr);
                    newAttrIds.Add(newAttrId);
                }

                // Deep copy children
                var childIds = new List<NodeId>();
                foreach (var childId in elem.Children)
                {
                    var copy = DeepCopyNode(OwnerReader.Required(elem, childId, storeless), newId, docId, store, nodeMapping);
                    if (copy is not null)
                        childIds.Add(copy.Id);
                }

                var newElem = new XdmElement
                {
                    StringValueResolver = store.StringValueResolver,
                    Id = newId,
                    Document = docId,
                    Parent = parentId,
                    Namespace = OwnerReader.MapNamespace(elem, elem.Namespace, store, storeless),
                    LocalName = elem.LocalName,
                    Prefix = elem.Prefix,
                    Attributes = newAttrIds,
                    Children = childIds,
                    NamespaceDeclarations = OwnerReader.MapDeclarations(elem, elem.NamespaceDeclarations, store, storeless),
                    TypeAnnotation = Keep ? elem.TypeAnnotation : Xdm.XdmTypeName.Untyped,
                    IsIdContent = Keep && elem.IsIdContent,
                };
                Remember(elem, newElem, store);
                newElem._stringValue = elem.StringValue;
                store.Register(newElem);
                return newElem;
            }

            case XdmText text:
            {
                var newId = store.NextId();
                nodeMapping?.TryAdd(text.Id, newId);
                var newText = new XdmText
                {
                    Id = newId,
                    Document = docId,
                    Parent = parentId,
                    Value = text.Value
                };
                store.Register(newText);
                return newText;
            }

            case XdmComment comment:
            {
                var newId = store.NextId();
                nodeMapping?.TryAdd(comment.Id, newId);
                var newComment = new XdmComment
                {
                    Id = newId,
                    Document = docId,
                    Parent = parentId,
                    Value = comment.Value
                };
                store.Register(newComment);
                return newComment;
            }

            case XdmProcessingInstruction pi:
            {
                var newId = store.NextId();
                nodeMapping?.TryAdd(pi.Id, newId);
                var newPi = new XdmProcessingInstruction
                {
                    Id = newId,
                    Document = docId,
                    Parent = parentId,
                    Target = pi.Target,
                    Value = pi.Value
                };
                store.Register(newPi);
                return newPi;
            }

            case XdmAttribute attr:
            {
                var newId = store.NextId();
                nodeMapping?.TryAdd(attr.Id, newId);
                var newAttr = new XdmAttribute
                {
                    Id = newId,
                    Document = docId,
                    Parent = parentId,
                    Namespace = OwnerReader.MapNamespace(attr, attr.Namespace, store, storeless),
                    LocalName = attr.LocalName,
                    Prefix = attr.Prefix,
                    Value = attr.Value,
                    TypeAnnotation = Keep ? attr.TypeAnnotation : Xdm.XdmTypeName.UntypedAtomic,
                    IsId = Keep && attr.IsId,
                    IsIdRef = Keep && attr.IsIdRef,
                };
                Remember(attr, newAttr, store);
                store.Register(newAttr);
                return newAttr;
            }

            case XdmNamespace ns:
            {
                var newId = store.NextId();
                nodeMapping?.TryAdd(ns.Id, newId);
                var newNs = new XdmNamespace
                {
                    Id = newId,
                    Document = docId,
                    Parent = parentId,
                    Prefix = ns.Prefix,
                    Uri = ns.Uri
                };
                store.Register(newNs);
                return newNs;
            }

            default:
                return null;
        }
    }
}

// ─── XSLT-aware format-number ───────────────────────────────────────────────

// ─── fn:copy-of ─────────────────────────────────────────────────────────────
