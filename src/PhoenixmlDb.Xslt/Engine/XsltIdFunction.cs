using System.Globalization;
using System.Numerics;
using System.Text;
using System.Xml;
using System.Runtime.CompilerServices;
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
/// fn:id($arg) — returns the elements with ID attributes matching the given IDREFS values.
/// Uses the context item's document tree.
/// </summary>
internal sealed class XsltIdFunction : PhoenixmlDb.XQuery.Ast.XQueryFunction
{
    private readonly DefaultXsltExecutionContext _context;
    private static readonly ConditionalWeakTable<XdmDocument, IdIndex> s_indexes = new();
    public XsltIdFunction(DefaultXsltExecutionContext context) => _context = context;

    public override QName Name => new(PhoenixmlDb.XQuery.Functions.FunctionNamespaces.Fn, "id");
    public override PhoenixmlDb.XQuery.Ast.XdmSequenceType ReturnType => new()
    {
        ItemType = PhoenixmlDb.XQuery.Ast.ItemType.Element,
        Occurrence = PhoenixmlDb.XQuery.Ast.Occurrence.ZeroOrMore
    };
    public override IReadOnlyList<PhoenixmlDb.XQuery.Ast.FunctionParameterDef> Parameters =>
    [
        new() { Name = new QName(NamespaceId.None, "arg"), Type = new PhoenixmlDb.XQuery.Ast.XdmSequenceType
            { ItemType = PhoenixmlDb.XQuery.Ast.ItemType.String, Occurrence = PhoenixmlDb.XQuery.Ast.Occurrence.ZeroOrMore } }
    ];

    public override ValueTask<object?> InvokeAsync(
        IReadOnlyList<object?> arguments,
        PhoenixmlDb.XQuery.Ast.ExecutionContext context)
    {
        var contextItem = context.ContextItem ?? _context.ContextItem;
        XdmDocument? doc = null;
        if (contextItem is XdmDocument d)
            doc = d;
        else if (contextItem is XdmNode n)
            doc = _context.FindDocumentForNode(n);
        if (doc == null)
            throw new XsltException("FODC0001: No context document for fn:id");

        return ValueTask.FromResult<object?>(FindElementsById(arguments[0], doc, _context._nodeStore!));
    }

    internal static object?[] FindElementsById(object? arg, XdmDocument doc, XdmInMemoryStore store)
    {
        var idValues = new HashSet<string>(StringComparer.Ordinal);
        CollectIdValues(arg, idValues);
        if (idValues.Count == 0)
            return Array.Empty<object?>();

        var index = s_indexes.GetValue(doc, static _ => new IdIndex());
        return index.Lookup(idValues, doc, store);
    }

    // XML whitespace: the separators fn:id tokenizes on, and what ID normalization strips.
    private static readonly char[] XmlWhitespace = [' ', '\t', '\n', '\r'];

    /// <summary>
    /// An ID attribute's value as an ID: whitespace-normalized. The xml:id specification requires
    /// it ("the value is normalized as if the attribute were declared ID"), so
    /// <c>xml:id="id3 "</c> is the ID <c>id3</c>. Comparing the raw value missed it: id('id3')
    /// found nothing (W3C key-076).
    /// </summary>
    internal static string NormalizeIdValue(string value) => value.Trim(XmlWhitespace);

    internal static void CollectIdValues(object? arg, HashSet<string> ids)
    {
        if (arg == null)
            return;
        if (arg is string s)
        {
            foreach (var part in s.Split(XmlWhitespace, StringSplitOptions.RemoveEmptyEntries))
                ids.Add(part);
        }
        else if (arg is object?[] arr)
        {
            foreach (var item in arr)
                CollectIdValues(item, ids);
        }
        else if (arg is IEnumerable<object?> seq)
        {
            foreach (var item in seq)
                CollectIdValues(item, ids);
        }
        else if (arg is XdmNode node)
        {
            foreach (var part in node.StringValue.Split(XmlWhitespace, StringSplitOptions.RemoveEmptyEntries))
                ids.Add(part);
        }
        else
        {
            // xs:untypedAtomic and the like: tokenized like any other string value.
            foreach (var part in arg.ToString()!.Split(XmlWhitespace, StringSplitOptions.RemoveEmptyEntries))
                ids.Add(part);
        }
    }

    private sealed class IdIndex
    {
        private readonly object _gate = new();
        private XdmInMemoryStore? _store;
        private Dictionary<string, List<(XdmElement Element, int Order)>>? _values;

        public object?[] Lookup(HashSet<string> ids, XdmDocument doc, XdmInMemoryStore store)
        {
            lock (_gate)
            {
                if (!ReferenceEquals(_store, store))
                {
                    _store = store;
                    _values = new(StringComparer.Ordinal);
                    var order = 0;
                    Walk(doc, store, _values, ref order);
                }

                List<(XdmElement Element, int Order)>? matches = null;
                foreach (var id in ids)
                {
                    if (_values!.TryGetValue(id, out var bucket))
                    {
                        matches ??= [];
                        matches.AddRange(bucket);
                    }
                }
                if (matches is null || matches.Count == 0)
                    return Array.Empty<object?>();

                matches.Sort(static (left, right) => left.Order.CompareTo(right.Order));
                var result = new List<object?>(matches.Count);
                var previous = -1;
                foreach (var match in matches)
                {
                    if (match.Order == previous)
                        continue;
                    result.Add(match.Element);
                    previous = match.Order;
                }
                return result.ToArray();
            }
        }

        private static void Walk(
            XdmNode node,
            XdmInMemoryStore store,
            Dictionary<string, List<(XdmElement Element, int Order)>> values,
            ref int order)
    {
        if (node is XdmElement elem)
        {
                var elementOrder = order++;
                var added = new HashSet<string>(StringComparer.Ordinal);
                foreach (var attr in store.EnumerateAttributes(elem))
            {
                var isId = attr.IsId || (attr.Namespace == NamespaceId.Xml && attr.LocalName == "id");
                    if (isId)
                        added.Add(NormalizeIdValue(attr.Value));
                }
                if (elem.IsIdContent)
                    added.Add(NormalizeIdValue(elem.StringValue));
                foreach (var id in added)
                {
                    if (!values.TryGetValue(id, out var bucket))
                        values[id] = bucket = [];
                    bucket.Add((elem, elementOrder));
            }
            foreach (var childId in elem.Children)
            {
                    if (store.GetNode(childId) is { } child)
                        Walk(child, store, values, ref order);
            }
        }
            else if (node is XdmDocument document)
        {
                foreach (var childId in document.Children)
            {
                    if (store.GetNode(childId) is { } child)
                        Walk(child, store, values, ref order);
                }
            }
        }
    }
}
