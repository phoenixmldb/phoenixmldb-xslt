using System.Globalization;
using System.Numerics;
using System.Runtime.CompilerServices;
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
/// XSLT key() function — looks up keys defined by xsl:key.
/// </summary>
internal sealed class XsltKeyFunction : PhoenixmlDb.XQuery.Ast.XQueryFunction
{
    private readonly DefaultXsltExecutionContext _context;
    private static readonly ConditionalWeakTable<DefaultXsltExecutionContext, KeyIndexCache> s_indexCaches = new();
    [ThreadStatic]
    private static HashSet<string>? _keysBeingBuilt;

    public XsltKeyFunction(DefaultXsltExecutionContext context) => _context = context;
    public override QName Name => new(PhoenixmlDb.XQuery.Functions.FunctionNamespaces.Fn, "key");
    public override PhoenixmlDb.XQuery.Ast.XdmSequenceType ReturnType => new()
    {
        ItemType = PhoenixmlDb.XQuery.Ast.ItemType.Node,
        Occurrence = PhoenixmlDb.XQuery.Ast.Occurrence.ZeroOrMore
    };
    public override IReadOnlyList<PhoenixmlDb.XQuery.Ast.FunctionParameterDef> Parameters =>
    [
        new() { Name = new QName(NamespaceId.None, "name"), Type = PhoenixmlDb.XQuery.Ast.XdmSequenceType.String },
        new() { Name = new QName(NamespaceId.None, "value"), Type = new PhoenixmlDb.XQuery.Ast.XdmSequenceType { ItemType = PhoenixmlDb.XQuery.Ast.ItemType.AnyAtomicType, Occurrence = PhoenixmlDb.XQuery.Ast.Occurrence.ZeroOrMore } }
    ];

    public override async ValueTask<object?> InvokeAsync(
        IReadOnlyList<object?> arguments,
        PhoenixmlDb.XQuery.Ast.ExecutionContext context)
    {
        var keyName = arguments[0]?.ToString() ?? "";

        // XTDE1260: Validate key name is a valid QName
        try
        {
            var colonIdx = keyName.IndexOf(':', StringComparison.Ordinal);
            if (colonIdx >= 0)
            {
                System.Xml.XmlConvert.VerifyNCName(keyName[..colonIdx]);
                System.Xml.XmlConvert.VerifyNCName(keyName[(colonIdx + 1)..]);
            }
            else
            {
                System.Xml.XmlConvert.VerifyNCName(keyName);
            }
        }
        catch (Exception ex) when (ex is System.Xml.XmlException or ArgumentException) // "" throws ArgumentException
        {
            throw new XsltException($"XTDE1260: The first argument of the key() function ('{keyName}') is not a valid QName");
        }

        // Look up the xsl:key definition in the stylesheet
        var keyDef = ResolveKeyDefinition(keyName);
        if (keyDef == null)
            throw new XsltException($"XTDE1260: No xsl:key declaration found with name '{keyName}'");

        // Detect re-entrancy (circular key references)
        var keysSet = _keysBeingBuilt ??= new HashSet<string>();
        if (!keysSet.Add(keyName))
            throw new XsltException($"XTDE0640: Circular reference detected in key '{keyName}'");

        try
        {
            // Collect individual lookup values from the second argument (typed for eq comparison)
            // In BC mode (XSLT 1.0), convert lookup values to strings first per XSLT 1.0 semantics
            var bcMode = _context.IsBackwardsCompatibleMode;
            var lookupTypedValues = bcMode
                ? GetIndividualStringValues(arguments[1]).Cast<object>().ToList()
                : GetIndividualTypedValues(arguments[1]);

            // Resolve collation comparer for string matching
            StringComparer? collationComparer = keyDef.Collation != null
                ? DefaultXsltExecutionContext.GetCollationComparer(keyDef.Collation) : null;

            // Find the document containing the context node (key() 2-arg searches context document)
            // Prefer XQuery context (set by path step evaluator) over XSLT context,
            // so that document('')/key(...) searches the stylesheet document, not the source.
            var contextItem = _context.CurrentItem ?? _context.ContextItem;
            // Guard: only when context is non-null (EvaluateKeyPattern passes null context)
            if (context != null)
            {
                object? focus;
                try
                {
                    focus = XQueryFocus.ItemOrNull(context);
                }
                catch (PhoenixmlDb.XQuery.Execution.XQueryRuntimeException ex) when (ex.ErrorCode == "XPDY0002")
                {
                    // Absent focus — in a function body, say. The two-argument form needs a
                    // context node, so that is XTDE1270 (error-1270a); the three-argument form
                    // does not use the focus at all.
                    if (arguments.Count <= 2)
                        throw new XsltException("XTDE1270: The key() function with two arguments requires a context node, but the focus is absent");
                    focus = null;
                }
                if (focus is XdmNode xqNode
                    && _context.FindDocumentForNode(xqNode) != null)
                    contextItem = xqNode;
            }

            // XTDE1270: key() requires document-rooted nodes
            XdmNode? searchRoot;
            var isSubtreeScoped = arguments.Count > 2;
            if (isSubtreeScoped)
            {
                // 3-argument: search subtree rooted at the third argument (XSLT 3.0 §16.3.2)
                var thirdArg = arguments[2];
                if (thirdArg is not XdmNode thirdNode || _context.FindDocumentForNode(thirdNode) == null)
                    throw new XsltException("XTDE1270: The root of the tree containing the node supplied as the third argument to key() is not a document node");
                searchRoot = thirdNode;
            }
            else
            {
                // 2-argument: search context document
                if (contextItem == null)
                    throw new XsltException("XTDE1270: The key() function with two arguments requires a context node, but there is no context node");
                if (contextItem is not XdmNode contextNode || _context.FindDocumentForNode(contextNode) == null)
                    throw new XsltException("XTDE1270: The root of the tree containing the context node is not a document node");
                searchRoot = _context.FindDocumentForNode(contextNode);
            }

            if (searchRoot is null)
                return Array.Empty<object>();

            KeyIndex index;
            if (_context.CanCacheLookupIndexes)
            {
                var cache = s_indexCaches.GetValue(_context, static _ => new KeyIndexCache());
                var cacheKey = new KeyIndexCacheKey(searchRoot, keyDef, bcMode);
                if (!cache.TryGetValue(cacheKey, out index!))
                {
                    index = await BuildIndexAsync(searchRoot, isSubtreeScoped, keyDef, bcMode, collationComparer).ConfigureAwait(false);
                    cache.TryAdd(cacheKey, index);
                }
            }
            else
            {
                index = await BuildIndexAsync(searchRoot, isSubtreeScoped, keyDef, bcMode, collationComparer).ConfigureAwait(false);
            }

            return index.Lookup(lookupTypedValues);
        }
        finally
        {
            keysSet.Remove(keyName);
        }
    }

    private async ValueTask<KeyIndex> BuildIndexAsync(
            XdmNode searchRoot,
            bool includeRoot,
            PhoenixmlDb.Xslt.Ast.XsltKey keyDef,
            bool backwardsCompatible,
            StringComparer? collationComparer)
    {
        var candidates = new List<XdmNode>();
        if (includeRoot)
                    candidates.Add(searchRoot);
                CollectDescendants(searchRoot, candidates);

        var index = new KeyIndex(keyDef.Composite, collationComparer);
        for (var order = 0; order < candidates.Count; order++)
            {
            var node = candidates[order];
                foreach (var def in keyDef.AllDefinitions)
                {
                bool matches;
                    using (var mc = _context.AcquireMatchContext())
                    matches = def.Match.Matches(node, mc.Value);
                if (!matches)
                    continue;

                        var useValues = await EvaluateUseExpression(def, node).ConfigureAwait(false);
                if (keyDef.Composite)
                            {
                    index.Add(new CompositeKey(useValues.Select(
                        value => NormalizeKeyValue(backwardsCompatible
                            ? DefaultXsltExecutionContext.StringValueOf(value)
                            : value)).ToArray()), node, order);
                }
                else
                                {
                    foreach (var value in useValues)
                                    {
                        index.Add(NormalizeKeyValue(backwardsCompatible
                            ? DefaultXsltExecutionContext.StringValueOf(value)
                            : value), node, order);
                                    }
                                }
                            }
                        }
        return index;
    }

    private static object NormalizeKeyValue(object value)
                        {
        if (value is XsUntypedAtomic untyped)
            return untyped.Value;
        if (value is XsAnyUri uri)
            return uri.Value;
        if (IsNumericForKey(value))
            return Convert.ToDouble(value, CultureInfo.InvariantCulture);
        return value;
    }

    private sealed class KeyIndexCache
                            {
        private readonly Dictionary<KeyIndexCacheKey, KeyIndex> _indexes = new();

        public bool TryGetValue(KeyIndexCacheKey key, out KeyIndex index) => _indexes.TryGetValue(key, out index!);

        public void TryAdd(KeyIndexCacheKey key, KeyIndex index) => _indexes.TryAdd(key, index);
    }

    private readonly struct KeyIndexCacheKey(XdmNode root, Ast.XsltKey definition, bool backwardsCompatible) : IEquatable<KeyIndexCacheKey>
                                {
        private readonly XdmNode _root = root;
        private readonly Ast.XsltKey _definition = definition;
        private readonly bool _backwardsCompatible = backwardsCompatible;

        public bool Equals(KeyIndexCacheKey other) =>
            ReferenceEquals(_root, other._root)
            && _definition.Name == other._definition.Name
            && _definition.Composite == other._definition.Composite
            && ReferenceEquals(_definition.PackageStylesheet, other._definition.PackageStylesheet)
            && string.Equals(_definition.Collation, other._definition.Collation, StringComparison.Ordinal)
            && _backwardsCompatible == other._backwardsCompatible;

        public override bool Equals(object? obj) => obj is KeyIndexCacheKey other && Equals(other);

        public override int GetHashCode()
                                    {
            var hash = new HashCode();
            hash.Add(RuntimeHelpers.GetHashCode(_root));
            hash.Add(_definition.Name);
            hash.Add(_definition.Composite);
            hash.Add(_definition.PackageStylesheet is null ? 0 : RuntimeHelpers.GetHashCode(_definition.PackageStylesheet));
            hash.Add(_definition.Collation, StringComparer.Ordinal);
            hash.Add(_backwardsCompatible);
            return hash.ToHashCode();
                                    }
                                }

    private sealed class KeyIndex
    {
        private readonly bool _composite;
        private readonly KeyValueComparer _comparer;
        private readonly Dictionary<object, List<IndexedNode>> _values;

        public KeyIndex(bool composite, StringComparer? collationComparer)
        {
            _composite = composite;
            _comparer = new KeyValueComparer(collationComparer);
            _values = new Dictionary<object, List<IndexedNode>>(_comparer);
        }

        public void Add(object key, XdmNode node, int order)
        {
            if (key is double number && double.IsNaN(number)
                || key is CompositeKey composite && composite.Values.Any(value => value is double n && double.IsNaN(n)))
                return;
            if (!_values.TryGetValue(key, out var bucket))
                _values[key] = bucket = [];
            if (bucket.Count == 0 || bucket[^1].Node.Id != node.Id)
                bucket.Add(new IndexedNode(node, order));
        }

        public object?[] Lookup(IReadOnlyList<object> lookupValues)
        {
            List<IndexedNode>? matches = null;
            if (_composite)
            {
                var key = new CompositeKey(lookupValues.Select(NormalizeKeyValue).ToArray());
                if (_values.TryGetValue(key, out var bucket))
                    matches = new List<IndexedNode>(bucket);
                            }
            else
            {
                foreach (var value in lookupValues)
                {
                    if (!_values.TryGetValue(NormalizeKeyValue(value), out var bucket))
                        continue;
                    matches ??= [];
                    matches.AddRange(bucket);
                        }
                    }

            if (matches is null || matches.Count == 0)
                return Array.Empty<object?>();
            matches.Sort(static (left, right) => left.Order.CompareTo(right.Order));
            var result = new List<object?>(matches.Count);
            NodeId previous = default;
            foreach (var match in matches)
            {
                if (result.Count > 0 && match.Node.Id == previous)
                    continue;
                result.Add(match.Node);
                previous = match.Node.Id;
                }
            return result.ToArray();
            }
        }

    private readonly record struct IndexedNode(XdmNode Node, int Order);

    private sealed class CompositeKey(object[] values)
        {
        public object[] Values { get; } = values;
        }

    private sealed class KeyValueComparer(StringComparer? collationComparer) : IEqualityComparer<object>
    {
        public new bool Equals(object? left, object? right)
        {
            if (left is CompositeKey lc && right is CompositeKey rc)
                return lc.Values.Length == rc.Values.Length
                    && lc.Values.Zip(rc.Values, (l, r) => KeyValueEquals(l, r, collationComparer)).All(static equal => equal);
            return left is not null && right is not null && KeyValueEquals(left, right, collationComparer);
    }

        public int GetHashCode(object obj)
        {
            if (obj is CompositeKey composite)
            {
                var hash = new HashCode();
                foreach (var value in composite.Values)
                    hash.Add(GetHashCode(value));
                return hash.ToHashCode();
            }
            if (obj is double number)
                return number.GetHashCode();
            if (obj is string text)
                return (collationComparer ?? StringComparer.Ordinal).GetHashCode(text);
            return obj.GetType().GetHashCode();
        }
    }
    /// <summary>
    /// Extracts individual string values from a key() argument.
    /// When the argument is a sequence, each item produces a separate lookup value.
    /// </summary>
    internal static HashSet<string> GetIndividualStringValues(object? value, StringComparer? comparer = null)
    {
        var values = new HashSet<string>(comparer ?? StringComparer.Ordinal);
        switch (value)
        {
            case null:
                break;
            case object[] arr:
                foreach (var item in arr)
                    values.Add(DefaultXsltExecutionContext.StringValueOf(item));
                break;
            case IEnumerable<object?> seq when value is not string && value is not XdmNode:
                foreach (var item in seq)
                    values.Add(DefaultXsltExecutionContext.StringValueOf(item));
                break;
            default:
                values.Add(DefaultXsltExecutionContext.StringValueOf(value));
                break;
        }
        return values;
    }

    /// <summary>
    /// Extracts individual typed values from a key() argument, preserving XPath types
    /// (integers, doubles, DateTimeOffset, etc.) instead of converting to strings.
    /// </summary>
    internal static List<object> GetIndividualTypedValues(object? value)
    {
        var values = new List<object>();
        switch (value)
        {
            case null:
                break;
            case ResultTreeFragment rtf:
                // RTFs (temporary trees from variables/params without as="") are string-valued
                values.Add(rtf.ToString());
                break;
            case object[] arr:
                foreach (var item in arr)
                {
                    if (item is ResultTreeFragment itemRtf)
                        values.Add(itemRtf.ToString());
                    else if (item != null)
                        values.Add(PhoenixmlDb.XQuery.Execution.QueryExecutionContext.Atomize(item) ?? item);
                }
                break;
            case IEnumerable<object?> seq when value is not string && value is not XdmNode:
                foreach (var item in seq)
                {
                    if (item is ResultTreeFragment seqRtf)
                        values.Add(seqRtf.ToString());
                    else if (item != null)
                        values.Add(PhoenixmlDb.XQuery.Execution.QueryExecutionContext.Atomize(item) ?? item);
                }
                break;
            default:
                values.Add(PhoenixmlDb.XQuery.Execution.QueryExecutionContext.Atomize(value) ?? value);
                break;
        }
        return values;
    }

    /// <summary>
    /// Compares two key values using XPath eq semantics for key matching.
    /// Returns true if the values are equal under typed comparison rules.
    /// NaN != NaN, different incompatible types → no match.
    /// </summary>
    internal static bool KeyValueEquals(object? useValue, object? lookupValue, StringComparer? collationComparer = null)
    {
        if (useValue is null || lookupValue is null)
            return useValue is null && lookupValue is null;

        // Normalize untyped-atomic and anyURI wrappers to their underlying string. Keys compare
        // "under the rules appropriate to the XPath eq operator" (XSLT 3.0 §20.2.2), and eq
        // casts xs:untypedAtomic to xs:string; xs:anyURI promotes to xs:string. A use="@attr"
        // value atomizes to xs:untypedAtomic (a CLR XsUntypedAtomic struct, not a string), so
        // without this it would never match a string lookup key.
        if (useValue is XsUntypedAtomic useUntyped)
            useValue = useUntyped.Value;
        else if (useValue is XsAnyUri useUri)
            useValue = useUri.Value;
        if (lookupValue is XsUntypedAtomic lookupUntyped)
            lookupValue = lookupUntyped.Value;
        else if (lookupValue is XsAnyUri lookupUri)
            lookupValue = lookupUri.Value;

        var useIsNumeric = IsNumericForKey(useValue);
        var lookupIsNumeric = IsNumericForKey(lookupValue);

        // Both numeric: compare with numeric promotion, NaN != NaN
        if (useIsNumeric && lookupIsNumeric)
        {
            var ud = Convert.ToDouble(useValue, System.Globalization.CultureInfo.InvariantCulture);
            var ld = Convert.ToDouble(lookupValue, System.Globalization.CultureInfo.InvariantCulture);
            if (double.IsNaN(ud) || double.IsNaN(ld))
                return false;
            return ud == ld;
        }

        // Both strings: string comparison (using collation if specified)
        if (useValue is string us && lookupValue is string ls)
            return collationComparer != null
                ? collationComparer.Equals(us, ls)
                : string.Equals(us, ls, StringComparison.Ordinal);

        // A string (untyped values included, per eq) against a number is not comparable, and
        // values that are not comparable are "regarded ... as being not equal". The untyped
        // value used to be cast to a number here, so key('k', 7) also returned nodes whose key
        // was xs:untypedAtomic("7") (W3C key-088, where Saxon returns only the integer 7s).
        if ((useValue is string && lookupIsNumeric) || (lookupValue is string && useIsNumeric))
            return false;

        // Date/time comparison with new types
        // As `eq` compares them: by the instant, with the implicit timezone for a value that
        // has none. A dateTime with no timezone was taken to be in UTC here, and a date or a
        // time was equal only to one written with the same timezone, so key() did not find
        // what `eq` called equal.
        if (useValue is XsDateTime uxdt && lookupValue is XsDateTime lxdt)
            return uxdt.CompareTo(lxdt) == 0;
        if (useValue is XsDate uxd && lookupValue is XsDate lxd)
            return uxd.CompareTo(lxd) == 0;
        if (useValue is XsTime uxt && lookupValue is XsTime lxt)
            return uxt.CompareTo(lxt) == 0;

        // DateTimeOffset comparison
        if (useValue is DateTimeOffset udto && lookupValue is DateTimeOffset ldto)
            return udto.UtcDateTime == ldto.UtcDateTime;

        // DateOnly comparison
        if (useValue is DateOnly udo && lookupValue is DateOnly ldo)
            return udo == ldo;

        // Fall back to object equality
        return object.Equals(useValue, lookupValue);
    }

    private static bool IsNumericForKey(object? obj) =>
        obj is byte or sbyte or short or ushort or int or uint or long or ulong
            or float or double or decimal or System.Numerics.BigInteger;

    /// <summary>
    /// Resolves a key name (lexical QName) to the corresponding XsltKey definition.
    /// Handles both unprefixed names and prefixed names like "baz:mykey".
    /// </summary>
    internal PhoenixmlDb.Xslt.Ast.XsltKey? ResolveKeyDefinition(string keyName)
    {
        // Try exact QName lookup (for unprefixed names)
        var qname = new QName(NamespaceId.None, keyName);
        if (_context._stylesheet.Keys.TryGetValue(qname, out var keyDef))
            return FilterToCallingPackage(keyDef);

        // Handle namespace-prefixed key names like "baz:mykey"
        var colonIdx = keyName.IndexOf(':', StringComparison.Ordinal);
        if (colonIdx > 0)
        {
            var prefix = keyName[..colonIdx];
            var localName = keyName[(colonIdx + 1)..];

            // Resolve prefix to namespace URI using stylesheet namespace bindings,
            // then use the parser's static namespace resolver (keys are stored with parser-time IDs)
            if (_context._stylesheet.Namespaces.TryGetValue(prefix, out var nsUri))
            {
                var nsId = StylesheetParser.ResolveNamespaceUri(nsUri);
                var nsQname = new QName(nsId, localName);
                if (_context._stylesheet.Keys.TryGetValue(nsQname, out keyDef))
                    return FilterToCallingPackage(keyDef);
            }

            // XsltStylesheet.Namespaces is a single prefix -> URI map written last-wins while
            // parsing, so a prefix bound to DIFFERENT URIs in different modules keeps only one
            // of them and the lookup above builds the wrong expanded name. Whether it works
            // then depends on module order alone: swapping two xsl:include lines flips a key
            // between resolving and XTDE1260.
            //
            // XSpec is the motivating case — a dozen of its modules each declare their own
            // xmlns:local with a distinct URI, and key('local:scenarios') failed in 27 of its
            // 162 suites for that reason.
            //
            // Fall back to the local name when it is UNAMBIGUOUS. Strictly the argument should
            // resolve against the in-scope namespaces of the element containing the key() call,
            // which needs the expression's static context at runtime; this is narrower but
            // sound where it applies, and it refuses to guess when it cannot tell.
            // Only keys in SOME namespace: key('my:k') must not find a key named plain 'k'
            // (error-1260e) — a prefixed name never expands to no namespace.
            var byLocalName = _context._stylesheet.Keys
                .Where(kv => kv.Key.Namespace != NamespaceId.None
                    && string.Equals(kv.Key.LocalName, localName, StringComparison.Ordinal))
                .ToList();
            if (byLocalName.Count == 1)
                return FilterToCallingPackage(byLocalName[0].Value);
        }

        return null;
    }

    /// <summary>
    /// Keys are LOCAL to their declaring package (XSLT 3.0 §3.6.2). Restrict the merged
    /// key definition to only those component definitions declared in the CALLING package
    /// (the package owning the executing template/function; <c>null</c> = principal).
    /// If the calling package declares no key of this name, returns <c>null</c> so the
    /// caller raises XTDE1260 (use-package-105); otherwise returns a view whose
    /// definitions are exactly the calling package's (use-package-102). Non-package
    /// stylesheets are unaffected: every key's <c>PackageStylesheet</c> is <c>null</c> and
    /// the current package is <c>null</c>, so all definitions are retained as before.
    /// </summary>
    private PhoenixmlDb.Xslt.Ast.XsltKey? FilterToCallingPackage(PhoenixmlDb.Xslt.Ast.XsltKey keyDef)
    {
        var callingPackage = XsltFormatNumberEngine.GetCurrentPackageStylesheet(_context);
        var kept = keyDef.AllDefinitions
            .Where(d => ReferenceEquals(d.PackageStylesheet, callingPackage))
            .ToList();
        if (kept.Count == 0)
            return null;
        // Fast path: nothing was filtered out — return the original definition unchanged.
        if (kept.Count == 1 && keyDef.OtherDefinitions is null && ReferenceEquals(kept[0], keyDef))
            return keyDef;
        var primary = kept[0];
        return new PhoenixmlDb.Xslt.Ast.XsltKey
        {
            Name = primary.Name,
            Match = primary.Match,
            Use = primary.Use,
            UseContent = primary.UseContent,
            Collation = primary.Collation,
            Composite = primary.Composite,
            PackageStylesheet = primary.PackageStylesheet,
            OtherDefinitions = kept.Count > 1 ? kept.Skip(1).ToList() : null
        };
    }

    /// <summary>
    /// Evaluates the use expression (or use content) for a matched node,
    /// returning individual typed values (preserving XPath types for proper eq comparison).
    /// </summary>
    private async ValueTask<List<object>> EvaluateUseExpression(PhoenixmlDb.Xslt.Ast.XsltKey keyDef, XdmNode node)
    {
        var values = new List<object>();
        _context.PushContextItem(node, 1, 1);
        try
        {
            object? result = null;
            if (keyDef.Use != null)
                result = await _context.EvaluateAsync(keyDef.Use).ConfigureAwait(false);
            else if (keyDef.UseContent != null)
                result = await _context.EvaluateSequenceConstructorInTemporaryOutputStateAsync(keyDef.UseContent).ConfigureAwait(false);
            else
                return values;

            // Each item in the result produces a separate key value (atomized, preserving type)
            if (result is null)
            {
                // null result → no key value
            }
            else if (result is object[] arr)
            {
                foreach (var item in arr)
                {
                    if (item != null)
                    {
                        var a = PhoenixmlDb.XQuery.Execution.QueryExecutionContext.Atomize(item);
                        values.Add(a ?? item);
                    }
                }
            }
            else if (result is IEnumerable<object?> seq && result is not string && result is not XdmNode)
            {
                foreach (var el in seq)
                {
                    if (el != null)
                    {
                        var a = PhoenixmlDb.XQuery.Execution.QueryExecutionContext.Atomize(el);
                        values.Add(a ?? el);
                    }
                }
            }
            else
            {
                var atomized = PhoenixmlDb.XQuery.Execution.QueryExecutionContext.Atomize(result);
                values.Add(atomized ?? result);
            }
        }
        finally
        {
            _context.PopContextItem();
        }
        return values;
    }

    private void CollectDescendants(object? node, List<XdmNode> descendants)
    {
        if (node == null || _context._nodeStore == null)
            return;

        if (node is XdmDocument doc)
        {
            foreach (var childId in doc.Children)
            {
                var child = _context._nodeStore.GetNode(childId);
                if (child != null)
                { descendants.Add(child); CollectDescendants(child, descendants); }
            }
        }
        else if (node is XdmElement elem)
        {
            // Include attributes
            foreach (var attrId in elem.Attributes)
            {
                var attr = _context._nodeStore.GetNode(attrId);
                if (attr != null)
                    descendants.Add(attr);
            }
            foreach (var childId in elem.Children)
            {
                var child = _context._nodeStore.GetNode(childId);
                if (child != null)
                { descendants.Add(child); CollectDescendants(child, descendants); }
            }
        }
    }
}
