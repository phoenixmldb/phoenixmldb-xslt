using System.Collections.Concurrent;
using System.Globalization;
using System.Xml;
using System.Xml.Linq;
using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.Xslt.Ast;

namespace PhoenixmlDb.Xslt.Engine;

public sealed partial class StylesheetParser
{

    /// <summary>
    /// XPST0017: Validates that function calls in match pattern predicates reference
    /// known functions (standard library or user-defined xsl:function).
    /// </summary>
    private static void ValidatePatternFunctionReferences(XsltStylesheet stylesheet)
    {
        var lib = PhoenixmlDb.XQuery.Functions.FunctionLibrary.Standard;
        // Well-known namespace IDs that contain standard functions
        var wellKnownNamespaces = new HashSet<NamespaceId>
        {
            NamespaceId.None,
            PhoenixmlDb.XQuery.Functions.FunctionNamespaces.Fn,
            PhoenixmlDb.XQuery.Functions.FunctionNamespaces.Xs,
            PhoenixmlDb.XQuery.Functions.FunctionNamespaces.Math,
            PhoenixmlDb.XQuery.Functions.FunctionNamespaces.Map,
            PhoenixmlDb.XQuery.Functions.FunctionNamespaces.Array,
            PhoenixmlDb.XQuery.Functions.FunctionNamespaces.Local,
            NamespaceId.Xslt,
        };

        foreach (var template in stylesheet.Templates)
        {
            if (template.Match != null)
            {
                ValidatePatternFunctionsInPattern(template.Match, stylesheet, lib, wellKnownNamespaces);
            }
        }
    }


    private static void ValidatePatternFunctionsInPattern(
        XsltPattern pattern, XsltStylesheet stylesheet,
        PhoenixmlDb.XQuery.Functions.FunctionLibrary lib,
        HashSet<NamespaceId> wellKnownNamespaces)
    {
        switch (pattern)
        {
            case PathPattern pp:
                foreach (var step in pp.Steps)
                {
                    foreach (var pred in step.Predicates)
                        ValidateFunctionCallsInExpression(pred, stylesheet, lib, wellKnownNamespaces);
                }
                break;
            case UnionPattern up:
                foreach (var p in up.Patterns)
                    ValidatePatternFunctionsInPattern(p, stylesheet, lib, wellKnownNamespaces);
                break;
            case ExceptPattern ep:
                ValidatePatternFunctionsInPattern(ep.Left, stylesheet, lib, wellKnownNamespaces);
                ValidatePatternFunctionsInPattern(ep.Right, stylesheet, lib, wellKnownNamespaces);
                break;
            case IntersectPattern ip:
                ValidatePatternFunctionsInPattern(ip.Left, stylesheet, lib, wellKnownNamespaces);
                ValidatePatternFunctionsInPattern(ip.Right, stylesheet, lib, wellKnownNamespaces);
                break;
            case DotPattern dp:
                foreach (var pred in dp.Predicates)
                    ValidateFunctionCallsInExpression(pred, stylesheet, lib, wellKnownNamespaces);
                break;
            case ParenthesizedPositionalPattern ppp:
                ValidatePatternFunctionsInPattern(ppp.Inner, stylesheet, lib, wellKnownNamespaces);
                foreach (var pred in ppp.Predicates)
                    ValidateFunctionCallsInExpression(pred, stylesheet, lib, wellKnownNamespaces);
                break;
        }
    }


    private XsltLiteralResultElement ParseLiteralResultElement(XElement element, SourceLocation? location)
    {
        // Determine the prefix the stylesheet author intended for this LRE.
        // The XmlReader-built `_elementPrefixMap` is authoritative: it records EVERY
        // element's source prefix (including empty string for default-namespace elements).
        // Map hit with empty value → element had no prefix in source, return null/empty
        // and let serialization use the default-namespace binding. Map hit with non-empty
        // → use that exact prefix. Only fall through to the LINQ walk on a true miss
        // (e.g. when the prefix map couldn't be built — DTD failure, etc.).
        //
        // Earlier versions tried to skip the map for elements LINQ-to-XML thought had no
        // prefix, but `XElement.GetPrefixOfNamespace` returns ANY ancestor's prefix that
        // maps to the element's namespace — so for an element in the default xhtml namespace
        // when both `xmlns="xhtml"` and `xmlns:h="xhtml"` are in scope, LINQ returned "h"
        // and the guard let stale prefix-map hits leak through. Recording the source's
        // empty prefix in the map closes that hole. (Martin Honnen Docbook TNG bug — first
        // surfaced as `<xsl:theme>`, persisted as `<xsl:link>` after the partial fix.)
        string? lrePrefix = null;
        if (element.Name.Namespace != XNamespace.None)
        {
            if (_elementPrefixMap != null && element is IXmlLineInfo eli && eli.HasLineInfo()
                && _elementPrefixMap.TryGetValue((eli.LineNumber, eli.LinePosition), out var originalPrefix))
            {
                lrePrefix = string.IsNullOrEmpty(originalPrefix) ? null : originalPrefix;
            }
            else
            {
                // Fallback: walk up ancestor namespace declarations
                var nsUri = element.Name.NamespaceName;
                var found = false;
                for (var el = element; el != null && !found; el = el.Parent)
                {
                    foreach (var a in el.Attributes().Where(a => a.IsNamespaceDeclaration && a.Value == nsUri))
                    {
                        if (a.Name.Namespace == XNamespace.None) // xmlns="..." (default ns)
                            lrePrefix = null;
                        else
                            lrePrefix = a.Name.LocalName; // xmlns:prefix="..."
                        found = true;
                        break;
                    }
                }
                if (!found)
                {
                    lrePrefix = element.GetPrefixOfNamespace(element.Name.Namespace);
                    if (string.IsNullOrEmpty(lrePrefix))
                        lrePrefix = null;
                }
            }
        }

        var name = new QName(
            new NamespaceId(0), // Would need proper namespace resolution
            element.Name.LocalName,
            lrePrefix
        );

        var attributes = new Dictionary<QName, XsltAttributeValueTemplate>();
        var namespaceDeclarations = new Dictionary<string, string>();
        var useAttributeSets = new List<QName>();
        var excludeResultPrefixes = new HashSet<string>();
        // exclude-result-prefixes names NAMESPACES (XSLT 3.0 §11.1.3): each prefix is resolved to
        // its URI on the element that carries the attribute, and a binding is excluded when its
        // URI is. Kept as prefix names, an ancestor's exclude-result-prefixes="c" (meaning c.uri)
        // also removed this element's own xmlns:c="e.uri" (W3C namespace-0911).
        var excludedUris = new HashSet<string>(StringComparer.Ordinal);
        static void AddInScopeUris(XElement e, HashSet<string> into)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (var x = e; x != null; x = x.Parent)
                foreach (var ns in x.Attributes().Where(a => a.IsNamespaceDeclaration))
                    if (seen.Add(ns.Name.LocalName == "xmlns" ? "" : ns.Name.LocalName)
                        && ns.Value is { Length: > 0 } u
                        && u is not ("http://www.w3.org/1999/XSL/Transform" or "http://www.w3.org/XML/1998/namespace"))
                        into.Add(u);
        }
        bool? inheritNamespaces = null;
        string? version = null;
        string? defaultCollation = null;
        Ast.ValidationMode? lreValidation = null;
        Ast.XsltTypeName? lreValidationType = null;

        foreach (var attr in element.Attributes())
        {
            if (attr.IsNamespaceDeclaration)
            {
                var prefix = attr.Name.LocalName == "xmlns" ? "" : attr.Name.LocalName;
                namespaceDeclarations[prefix] = attr.Value;
            }
            else if (attr.Name.Namespace == XsltNs)
            {
                // XSLT extension attributes
                switch (attr.Name.LocalName)
                {
                    case "use-attribute-sets":
                        foreach (var n in attr.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        {
                            useAttributeSets.Add(ParseQName(n, element));
                        }
                        break;
                    case "inherit-namespaces":
                        // XSLT 3.0: accepts "yes", "no", "true", "false", "1", "0" with whitespace
                        inheritNamespaces = attr.Value.Trim() switch
                        {
                            "yes" or "true" or "1" => true,
                            "no" or "false" or "0" => false,
                            _ => null
                        };
                        break;
                    case "exclude-result-prefixes":
                        foreach (var p in attr.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (p == "#all")
                            {
                                excludeResultPrefixes.Add(p);
                                AddInScopeUris(element, excludedUris);
                            }
                            else if (p == "#default")
                            {
                                // XTSE0809: #default requires a default namespace binding
                                if (string.IsNullOrEmpty(element.GetDefaultNamespace().NamespaceName))
                                    throw new XsltException("XTSE0809: The value '#default' is used in exclude-result-prefixes but the element has no default namespace",
                                        GetSourceLocation(element));
                                excludedUris.Add(element.GetDefaultNamespace().NamespaceName);
                            }
                            else
                            {
                                // XTSE0808: prefix must have an in-scope namespace binding
                                var ns = element.GetNamespaceOfPrefix(p);
                                if (ns == null)
                                    throw new XsltException($"XTSE0808: Namespace prefix '{p}' used in exclude-result-prefixes is not declared",
                                        GetSourceLocation(element));
                                excludedUris.Add(ns.NamespaceName);
                            }
                        }
                        break;
                    case "extension-element-prefixes":
                        foreach (var p in attr.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                        {
                            // XTSE1430: validate prefix is bound
                            if (p != "#default")
                            {
                                var extNs = element.GetNamespaceOfPrefix(p);
                                if (extNs == null)
                                    throw new XsltException($"XTSE1430: Namespace prefix '{p}' used in extension-element-prefixes is not declared",
                                        GetSourceLocation(element));
                                if (ReservedExtensionNamespaceError(element, extNs.NamespaceName) is { } reserved)
                                    throw new XsltException(reserved, GetSourceLocation(element));
                                excludedUris.Add(extNs.NamespaceName);
                            }
                            else if (element.GetDefaultNamespace().NamespaceName is { Length: > 0 } extDefault)
                                excludedUris.Add(extDefault);
                        }
                        break;
                    case "version":
                        // xsl:version sets the effective XSLT version for this subtree
                        version = attr.Value.Trim();
                        break;
                    // Other valid XSLT attributes on LREs per spec section 11.1
                    case "default-collation":
                        defaultCollation = ResolveDefaultCollation(attr.Value.Trim());
                        break;
                    case "default-mode":
                    case "expand-text":
                    case "use-when":
                    case "xpath-default-namespace":
                        break;
                    case "type":
                        // XTSE1660: Non-schema-aware processor must reject xsl:type
                        if (ShouldRejectSchemaAware)
                            throw new XsltException("XTSE1660: A non-schema-aware XSLT processor must not accept the xsl:type attribute",
                                GetSourceLocation(element));
                        lreValidationType = ParseValidationType(attr, element);
                        break;
                    case "validation":
                        // XTSE1660: Non-schema-aware processor can only accept strip/preserve/lax
                        if (attr.Value.Trim() is "strict" && ShouldRejectSchemaAware)
                            throw new XsltException($"XTSE1660: A non-schema-aware XSLT processor must not accept xsl:validation=\"{attr.Value.Trim()}\"",
                                GetSourceLocation(element));
                        lreValidation = ParseValidationMode(attr);
                        break;
                    case "default-validation":
                        // xsl:default-validation is "preserve" or "strip" (§3.5): XTSE0020.
                        if (attr.Value.Trim() is not ("preserve" or "strip"))
                            throw new XsltException($"XTSE0020: xsl:default-validation must be preserve or strip, not \"{attr.Value.Trim()}\"",
                                GetSourceLocation(element));
                        break;
                    default:
                        // Forwards compatibility: ignore unknown XSLT attributes when
                        // effective version > 3.0 (per XSLT spec section 3.8)
                        var lreEffectiveVersion = version ?? GetEffectiveVersion(element);
                        if (ParseVersionNumber(lreEffectiveVersion) > 3.0m)
                            break;
                        throw new XsltException(
                            $"XTSE0805: Attribute '{attr.Name.LocalName}' in the XSLT namespace is not permitted on a literal result element",
                            GetSourceLocation(element));
                }
            }
            else
            {
                // Resolve the attribute's namespace URI to a NamespaceId (thread-safe intern)
                var attrNsName = attr.Name.NamespaceName;
                var attrNsId = ResolveNamespaceUri(attrNsName);
                // Use prefix map from XmlReader when available (preserves original prefix
                // even when multiple prefixes share the same namespace URI)
                string? attrPrefix = null;
                if (_elementPrefixMap != null && attr is IXmlLineInfo attrLi && attrLi.HasLineInfo())
                    _elementPrefixMap.TryGetValue((attrLi.LineNumber, attrLi.LinePosition), out attrPrefix);
                attrPrefix ??= element.GetPrefixOfNamespace(attr.Name.Namespace);
                var attrName = new QName(
                    attrNsId,
                    attr.Name.LocalName,
                    attrPrefix
                );
                attributes[attrName] = ParseAvt(attr.Value, element, attr);
            }
        }

        // Inherit namespace declarations and exclude-result-prefixes from ancestor elements
        for (var ancestor = element.Parent; ancestor != null; ancestor = ancestor.Parent)
        {
            // The attribute list itself, not Attributes().Where(...): this runs for each ancestor
            // of each literal result element, and the iterators were a measurable part of a
            // stylesheet compile's allocation (#401).
            for (var nsAttr = ancestor.FirstAttribute; nsAttr != null; nsAttr = nsAttr.NextAttribute)
            {
                if (!nsAttr.IsNamespaceDeclaration)
                    continue;
                var prefix = nsAttr.Name.LocalName == "xmlns" ? "" : nsAttr.Name.LocalName;
                namespaceDeclarations.TryAdd(prefix, nsAttr.Value);
            }

            // Inherit exclude-result-prefixes from ancestor XSLT elements
            // §7.1.2: #all excludes only namespaces in scope on the declaring element,
            // so expand to actual prefixes rather than passing through literally.
            var erpAttr = ancestor.Attribute("exclude-result-prefixes")
                          ?? ancestor.Attribute(XsltNs + "exclude-result-prefixes");
            if (erpAttr != null)
            {
                foreach (var p in erpAttr.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (p == "#all")
                        AddInScopeUris(ancestor, excludedUris);
                    else if (p == "#default")
                    {
                        if (ancestor.GetDefaultNamespace().NamespaceName is { Length: > 0 } du)
                            excludedUris.Add(du);
                    }
                    else if (ancestor.GetNamespaceOfPrefix(p) is { } pns)
                        excludedUris.Add(pns.NamespaceName);
                }
            }

            // Inherit extension-element-prefixes the same way: a namespace designated as an
            // extension namespace on an ancestor is not copied to literal result elements
            // (XSLT 3.0 §11.1.3). Only the LRE's own xsl:extension-element-prefixes was honoured,
            // so the ISO Schematron skeleton's stylesheet-level extension-element-prefixes="exsl"
            // put xmlns:exsl on every validator it generated.
            var eepAttr = ancestor.Attribute("extension-element-prefixes")
                          ?? ancestor.Attribute(XsltNs + "extension-element-prefixes");
            if (eepAttr != null)
            {
                foreach (var p in eepAttr.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    var eu = p == "#default" ? ancestor.GetDefaultNamespace().NamespaceName
                        : ancestor.GetNamespaceOfPrefix(p)?.NamespaceName;
                    if (!string.IsNullOrEmpty(eu))
                        excludedUris.Add(eu);
                }
            }
        }

        // The runtime matches bindings by prefix, so name every binding of this element whose
        // URI is excluded (the default namespace as #default).
        foreach (var (nsPrefix, nsUri) in namespaceDeclarations)
            if (excludedUris.Contains(nsUri))
                excludeResultPrefixes.Add(nsPrefix.Length == 0 ? "#default" : nsPrefix);

        // Resolve xml:base on LRE for static-base-uri() of descendant expressions
        var xmlBase = element.Attribute(XNamespace.Xml + "base");
        string? staticBaseUri = null;
        if (xmlBase != null)
            staticBaseUri = ResolveEffectiveBaseUri(element)?.ToString();

        return new XsltLiteralResultElement
        {
            Location = location,
            Name = name,
            SourceNamespaceName = element.Name.NamespaceName,
            Attributes = attributes,
            NamespaceDeclarations = NamespaceSets.Shared(element, namespaceDeclarations),
            UseAttributeSets = useAttributeSets,
            InheritNamespaces = inheritNamespaces,
            ExcludeResultPrefixes = excludeResultPrefixes,
            Version = version,
            DefaultCollation = defaultCollation,
            StaticBaseUri = staticBaseUri,
            Validation = lreValidation,
            ValidationType = lreValidationType,
            Content = ParseSequenceConstructor(element)
        };
    }


    private XsltAttributeValueTemplate ParseAvt(string value, XElement context, System.Xml.Linq.XAttribute? sourceAttribute = null)
    {
        // D2 source-location-audit: when the AVT comes from a real attribute, compute
        // the file-absolute position of every inner {…} expression's first character
        // and pass it through ParseExprAt so runtime errors pin to the offending
        // token, not to the start of the attribute. Multi-line AVTs are handled by
        // counting newlines in the prefix.
        var (avtBaseLine, avtBaseCol, moduleUri) = ComputeAvtBasePosition(sourceAttribute);
        return ParseAvtCore(value, context, avtBaseLine, avtBaseCol, moduleUri);
    }


    /// <summary>
    /// D3: parse an AVT-style template that comes from element text content rather
    /// than an attribute value (e.g. expand-text=yes TVT). Uses the first descendant
    /// <see cref="XText"/>'s IXmlLineInfo to seed the base position so inner-expression
    /// errors carry the right file (line, col).
    /// </summary>
    private XsltAttributeValueTemplate ParseAvtFromText(string value, XElement context)
    {
        var (line, col, module) = ComputeTextBasePosition(context);
        return ParseAvtCore(value, context, line, col, module);
    }


    private XsltAttributeValueTemplate ParseAvtCore(string value, XElement context, int avtBaseLine, int avtBaseCol, string? moduleUri)
    {
        var parts = new List<AvtPart>();
        var current = 0;

        while (current < value.Length)
        {
            var openBrace = value.IndexOf('{', current);

            if (openBrace < 0)
            {
                // No more expressions, rest is literal
                if (current < value.Length)
                {
                    CheckUnescapedRightBrace(value[current..], context);
                    parts.Add(new AvtLiteral { Value = UnescapeAvt(value[current..]) });
                }
                break;
            }

            // Check for escaped brace
            if (openBrace + 1 < value.Length && value[openBrace + 1] == '{')
            {
                CheckUnescapedRightBrace(value[current..(openBrace + 1)], context);
                parts.Add(new AvtLiteral { Value = UnescapeAvt(value[current..(openBrace + 1)]) });
                current = openBrace + 2;
                continue;
            }

            // Add literal before the brace
            if (openBrace > current)
            {
                CheckUnescapedRightBrace(value[current..openBrace], context);
                parts.Add(new AvtLiteral { Value = UnescapeAvt(value[current..openBrace]) });
            }

            // Find closing brace
            var closeBrace = FindMatchingBrace(value, openBrace);
            if (closeBrace < 0)
            {
                throw new XsltException("XTSE0350: Unmatched '{' in attribute value template", GetSourceLocation(context));
            }

            var expr = value[(openBrace + 1)..closeBrace];
            // Empty expressions {} or comment-only expressions {(: ... :)}
            // produce empty text per XSLT 3.0 spec
            var exprTrimmed = StripXPathComments(expr).Trim();
            if (exprTrimmed.Length == 0)
            {
                // Empty expression — produces empty string (vacuous text node)
                // Don't add anything; this effectively disappears
            }
            else
            {
                XQueryExpression innerExpr;
                if (avtBaseLine > 0)
                {
                    // Compute absolute (line, col) of the character just past the '{'.
                    var (lineOffset, colOnFinalLine) = OffsetToLineColumn(value, openBrace + 1);
                    var innerLine = avtBaseLine + lineOffset;
                    var innerCol = lineOffset == 0 ? avtBaseCol + colOnFinalLine : colOnFinalLine + 1;
                    innerExpr = ParseExprAt(expr, innerLine, innerCol, moduleUri);
                }
                else
                {
                    innerExpr = ParseExpr(expr);
                }
                parts.Add(new AvtExpression { Expression = innerExpr });
            }

            current = closeBrace + 1;
        }

        if (parts.Count == 0)
        {
            parts.Add(new AvtLiteral { Value = "" });
        }

        return new XsltAttributeValueTemplate { Parts = parts };
    }


    private XsltPattern ParsePattern(string pattern, XElement context)
    {
        // Strip XPath comments (:...:) before parsing. Comments can nest.
        pattern = StripXPathComments(pattern);

        // XTSE1060: current-group() is not allowed in patterns
        if (System.Text.RegularExpressions.Regex.IsMatch(pattern, @"\bcurrent-group\s*\("))
            throw new XsltException("XTSE1060: current-group() is not allowed in a pattern", GetSourceLocation(context));
        // XTSE1070: current-grouping-key() is not allowed in patterns
        if (System.Text.RegularExpressions.Regex.IsMatch(pattern, @"\bcurrent-grouping-key\s*\("))
            throw new XsltException("XTSE1070: current-grouping-key() is not allowed in a pattern", GetSourceLocation(context));
        // XTSE3470: current-merge-group() is not allowed in patterns
        if (System.Text.RegularExpressions.Regex.IsMatch(pattern, @"\bcurrent-merge-group\s*\("))
            throw new XsltException("XTSE3470: current-merge-group() is not allowed in a pattern", GetSourceLocation(context));
        // XTSE3500: current-merge-key() is not allowed in patterns
        if (System.Text.RegularExpressions.Regex.IsMatch(pattern, @"\bcurrent-merge-key\s*\("))
            throw new XsltException("XTSE3500: current-merge-key() is not allowed in a pattern", GetSourceLocation(context));

        // Split union patterns at '|' outside of brackets
        var unionParts = SplitUnionPattern(pattern);
        if (unionParts.Count > 1)
        {
            var parsedParts = unionParts.Select(p => ParsePattern(p.Trim(), context)).ToList();
            // XTSE0340: Union operator '|' is not allowed with predicate patterns (.[pred])
            // because '|' only applies to node patterns, not atomic value patterns
            if (parsedParts.Any(p => p is DotPattern))
                throw new XsltException("XTSE0340: Union operator '|' is not allowed with predicate patterns", GetSourceLocation(context));
            return new UnionPattern
            {
                Patterns = parsedParts
            };
        }

        // XSLT 3.0: Split on 'except'/'intersect' keywords at the top level
        // Per grammar: IntersectExceptPattern ::= PathPattern (('intersect' | 'except') PathPattern)*
        {
            var exceptIntersectParts = SplitExceptIntersect(pattern);
            if (exceptIntersectParts != null)
            {
                // Build left-associative chain: A except B except C → (A except B) except C
                var result = ParsePattern(exceptIntersectParts[0].Part.Trim(), context);
                for (var idx = 1; idx < exceptIntersectParts.Count; idx++)
                {
                    var right = ParsePattern(exceptIntersectParts[idx].Part.Trim(), context);
                    result = exceptIntersectParts[idx].IsExcept
                        ? new ExceptPattern { Left = result, Right = right }
                        : new IntersectPattern { Left = result, Right = right };
                }
                return result;
            }
        }

        // Handle "/" (document root) pattern, optionally with predicates in parenthesized form: "/", "(/)[pred]"
        // Note: "/[pred]" without parens is a syntax error per bug 18861 (XTSE0340)
        {
            var trimmedRoot = pattern.Trim();
            var wasParenthesized = false;
            // Unwrap parenthesized form: (/)[pred] → /[pred]
            if (trimmedRoot.StartsWith("(/)", StringComparison.Ordinal))
            {
                trimmedRoot = "/" + trimmedRoot[3..].TrimStart();
                wasParenthesized = true;
            }
            if (trimmedRoot == "/" || (wasParenthesized && trimmedRoot.Length > 1 && trimmedRoot[0] == '/'
                && trimmedRoot.AsSpan(1).TrimStart().StartsWith("[")))
            {
                var predicates = new List<XQueryExpression>();
                var predPart = trimmedRoot[1..].Trim();
                while (predPart.StartsWith('['))
                {
                    var bracketDepth = 0;
                    var k = 0;
                    for (; k < predPart.Length; k++)
                    {
                        if (predPart[k] == '[') bracketDepth++;
                        else if (predPart[k] == ']') { bracketDepth--; if (bracketDepth == 0) break; }
                        else if (predPart[k] == '\'' || predPart[k] == '"')
                        {
                            var q = predPart[k];
                            k++;
                            while (k < predPart.Length && predPart[k] != q) k++;
                        }
                    }
                    if (k < predPart.Length)
                    {
                        var predExpr = predPart[1..k];
                        try { predicates.Add(ParseExpression(predExpr, context)); }
#pragma warning disable CA1031 // Intentional broad catch — see comment below
                        catch (Exception)
                        {
                            // Predicate parsing may fail during pattern optimization (e.g. forward
                            // references, complex expressions). The predicate is still evaluated at
                            // runtime via the full XPath evaluator; skipping it here only means this
                            // optimization path won't pre-filter using it.
                        }
#pragma warning restore CA1031
                        predPart = predPart[(k + 1)..].Trim();
                    }
                    else break;
                }
                return new PathPattern
                {
                    Steps = [new PatternStep
                    {
                        Axis = Axis.Self,
                        NodeTest = new KindTest { Kind = XdmNodeKind.Document },
                        Predicates = predicates
                    }]
                };
            }

            // "/[pred]" without parentheses is a syntax error per bug 18861
            if (!wasParenthesized && trimmedRoot.Length > 1 && trimmedRoot[0] == '/'
                && trimmedRoot.AsSpan(1).TrimStart().StartsWith("["))
                throw new XsltException("XTSE0340: /[predicate] is not a valid pattern; use (/)[predicate] instead", GetSourceLocation(context));
        }

        // Handle "." and ".[pred1][pred2]..." patterns (XSLT 3.0: matches any item)
        // Allow whitespace between "." and "[" per XPath grammar
        {
            var trimmedPat = pattern.Trim();
            if (trimmedPat == "." || (trimmedPat.Length > 1 && trimmedPat[0] == '.'
                && trimmedPat.AsSpan(1).TrimStart().StartsWith("[")))
            {
                var predicates = new List<XQueryExpression>();
                // Extract all predicate expressions [pred1][pred2]...
                var predPart = trimmedPat[1..].Trim();
                while (predPart.StartsWith('['))
                {
                    // Find matching ']', respecting nesting
                    var bracketDepth = 0;
                    var k = 0;
                    for (; k < predPart.Length; k++)
                    {
                        if (predPart[k] == '[') bracketDepth++;
                        else if (predPart[k] == ']') { bracketDepth--; if (bracketDepth == 0) break; }
                        else if (predPart[k] == '\'' || predPart[k] == '"')
                        {
                            var q = predPart[k];
                            k++;
                            while (k < predPart.Length && predPart[k] != q) k++;
                        }
                    }
                    if (k < predPart.Length)
                    {
                        var predExpr = predPart[1..k];
                        try
                        {
                            predicates.Add(ParseExpression(predExpr, context));
                        }
#pragma warning disable CA1031 // Intentional broad catch — see comment below
                        catch (Exception)
                        {
                            // Predicate parsing may fail during pattern optimization (e.g. forward
                            // references, complex expressions). The predicate is still evaluated at
                            // runtime via the full XPath evaluator; skipping it here only means this
                            // optimization path won't pre-filter using it.
                        }
#pragma warning restore CA1031
                        predPart = predPart[(k + 1)..].Trim();
                    }
                    else break;
                }
                return new DotPattern { Predicates = predicates };
            }
        }

        // XTSE0340: Parenthesized predicate patterns like "(.[pred])" are not valid
        {
            var trimmedPat = pattern.Trim();
            if (trimmedPat.StartsWith('(') && trimmedPat.EndsWith(')'))
            {
                var inner = trimmedPat[1..^1].Trim();
                if (inner.Length > 0 && inner[0] == '.' && (inner.Length == 1 || inner.AsSpan(1).TrimStart().StartsWith("[")))
                    throw new XsltException("XTSE0340: Predicate pattern cannot be parenthesized", GetSourceLocation(context));
            }
        }

        // Parenthesized pattern with an OUTER predicate: "(P)[pred1][pred2]...".
        // The predicate filters the whole sequence matching P (document order), which is
        // different from folding it onto P's last step. See W3C match-076.
        {
            var parenPositional = TryParseParenthesizedPositionalPattern(pattern.Trim(), context);
            if (parenPositional != null)
                return parenPositional;
        }

        // Expand parenthesized unions within path steps:
        // "x/(child::a|descendant::b)" → "x/child::a | x/descendant::b"
        {
            var expanded = ExpandParenthesizedUnions(pattern.Trim());
            if (expanded != null)
            {
                return new UnionPattern
                {
                    Patterns = expanded.Select(p => ParsePattern(p.Trim(), context)).ToList()
                };
            }
        }

        // Expand parenthesized except/intersect within path steps:
        // "x/(descendant::a except child::a)" → ExceptPattern(x/descendant::a, x/child::a)
        // Context-scoped matching ensures both sides are evaluated from the same ancestor.
        {
            var parenExcept = TryExpandParenthesizedExceptIntersect(pattern.Trim(), context);
            if (parenExcept != null)
                return parenExcept;
        }

        // key() function call patterns: key('name', value), key('name', value)//child, etc.
        {
            var keyPattern = TryParseKeyPattern(pattern.Trim(), context);
            if (keyPattern != null)
                return keyPattern;
        }

        // id() function call patterns: id(value), id(value)//child, etc.
        {
            var idPattern = TryParseIdPattern(pattern.Trim(), context);
            if (idPattern != null)
                return idPattern;
        }

        // XSLT 3.0: Variable reference patterns: $var, $var/path, $var//path
        {
            var varPattern = TryParseVariableReferencePattern(pattern.Trim(), context);
            if (varPattern != null)
                return varPattern;
        }

        // XSLT 3.0: doc() function patterns: doc('uri'), doc('uri')/path, doc('uri')//path
        {
            var docPattern = TryParseDocFunctionPattern(pattern.Trim(), context);
            if (docPattern != null)
                return docPattern;
        }

        // Simple path pattern — handle '//' by splitting carefully
        var steps = new List<PatternStep>();
        var trimmed = pattern.Trim();
        var startsWithRoot = false;

        // Split into segments, tracking whether '//' was used between them
        var segments = new List<(string name, bool descendantSeparator)>();
        var i = 0;

        // Detect leading '/' or '//'
        if (i < trimmed.Length && trimmed[i] == '/')
        {
            i++;
            if (i < trimmed.Length && trimmed[i] == '/')
            {
                // Leading '//' — descendant of root (match anywhere)
                i++;
                var seg = ReadSegment(trimmed, ref i);
                if (!string.IsNullOrWhiteSpace(seg))
                    segments.Add((seg, true));
            }
            else
            {
                // Leading '/' — direct child of document root
                startsWithRoot = true;
                var seg = ReadSegment(trimmed, ref i);
                if (!string.IsNullOrWhiteSpace(seg))
                    segments.Add((seg, false));
            }
        }
        else if (i < trimmed.Length)
        {
            var seg = ReadSegment(trimmed, ref i);
            if (!string.IsNullOrWhiteSpace(seg))
                segments.Add((seg, false));
        }

        // Parse remaining segments
        while (i < trimmed.Length)
        {
            if (trimmed[i] == '/')
            {
                i++;
                if (i < trimmed.Length && trimmed[i] == '/')
                {
                    // '//' separator
                    i++;
                    var seg = ReadSegment(trimmed, ref i);
                    if (!string.IsNullOrWhiteSpace(seg))
                        segments.Add((seg, true));
                }
                else
                {
                    // '/' separator
                    var seg = ReadSegment(trimmed, ref i);
                    if (!string.IsNullOrWhiteSpace(seg))
                        segments.Add((seg, false));
                }
            }
            else
            {
                break; // shouldn't happen
            }
        }

        // If pattern starts with '/', prepend a document-root step
        if (startsWithRoot)
        {
            steps.Add(new PatternStep
            {
                Axis = Axis.Self,
                NodeTest = new KindTest { Kind = XdmNodeKind.Document }
            });
        }

        foreach (var (part, descendantSep) in segments)
        {
            var axis = Axis.Child;
            // Trim whitespace that can surround a step when comments/whitespace appear around
            // the '/' separator, e.g. "*/(: c :) a" → "*/ a" → step " a". See W3C match-215.
            var name = part.Trim();

            // Extract predicates (e.g., "item[@type='a']" -> name="item", predicates=["@type='a'"])
            var predicates = new List<XQueryExpression>();
            var predStart = name.IndexOf('[', StringComparison.Ordinal);
            if (predStart >= 0)
            {
                var predPart = name[predStart..];
                // Whitespace is permitted between a NodeTest and its predicate
                // (e.g. "letters [true()]"); trim it so the node test stays valid.
                name = name[..predStart].Trim();

                // Parse each predicate expression between matching brackets
                var pPos = 0;
                while (pPos < predPart.Length)
                {
                    if (predPart[pPos] == '[')
                    {
                        pPos++;
                        var depth = 1;
                        var exprStart = pPos;
                        while (pPos < predPart.Length && depth > 0)
                        {
                            if (predPart[pPos] == '[') depth++;
                            else if (predPart[pPos] == ']') depth--;
                            if (depth > 0) pPos++;
                        }
                        if (pPos > exprStart)
                        {
                            var exprText = predPart[exprStart..pPos].Trim();
                            if (!string.IsNullOrEmpty(exprText))
                            {
                                try
                                {
                                    predicates.Add(ParseExpression(exprText, context));
                                }
#pragma warning disable CA1031 // Predicate parsing failure should not crash pattern parsing
                                catch (Exception ex) when (ex is not XsltException && ex is not PhoenixmlDb.XQuery.Execution.XQueryRuntimeException)
                                {
                                    // If predicate parsing fails for non-static reasons, skip it
                                }
#pragma warning restore CA1031
                            }
                        }
                        if (pPos < predPart.Length) pPos++; // skip ']'
                    }
                    else
                    {
                        pPos++;
                    }
                }
            }

            var explicitAxis = false;
            if (name.StartsWith('@'))
            {
                axis = Axis.Attribute;
                explicitAxis = true;
                name = name[1..];
            }
            else if (name.StartsWith("attribute::", StringComparison.Ordinal))
            {
                axis = Axis.Attribute;
                explicitAxis = true;
                name = name["attribute::".Length..];
            }
            else if (name.StartsWith("child::", StringComparison.Ordinal))
            {
                axis = Axis.Child;
                explicitAxis = true;
                name = name["child::".Length..];
            }
            else if (name.StartsWith("self::", StringComparison.Ordinal))
            {
                axis = Axis.Self;
                explicitAxis = true;
                name = name["self::".Length..];
            }
            else if (name.StartsWith("descendant-or-self::", StringComparison.Ordinal))
            {
                axis = Axis.DescendantOrSelf;
                explicitAxis = true;
                name = name["descendant-or-self::".Length..];
            }
            else if (name.StartsWith("descendant::", StringComparison.Ordinal))
            {
                axis = Axis.Descendant;
                explicitAxis = true;
                name = name["descendant::".Length..];
            }
            else if (name.StartsWith("namespace::", StringComparison.Ordinal))
            {
                axis = Axis.Namespace;
                explicitAxis = true;
                name = name["namespace::".Length..];
            }
            else if (name.StartsWith("parent::", StringComparison.Ordinal) || name.StartsWith("..", StringComparison.Ordinal))
            {
                // A step of a pattern has a forward axis only (XSLT 3.0 §5.5.2); ".." and parent::
                // are allowed in its predicates, not as a step. match="/.." was taken as a rule
                // for the parent of the root, which matches nothing (W3C match-213).
                throw new XsltException($"XTSE0340: The parent axis ('{name}') is not allowed in a pattern step", GetSourceLocation(context));
            }
            else if (name == ".")
            {
                axis = Axis.Self;
                explicitAxis = true;
                name = "*";
            }

            // XTSE0340/XPST0017: Reject function calls that aren't valid pattern functions
            // Valid pattern functions (key, id, doc, document, root, element-with-id) are handled earlier.
            // Any remaining name with '(' that isn't a recognized kind test or valid function is invalid.
            if (name.Contains('(', StringComparison.Ordinal) && name.EndsWith(')')
                && !name.StartsWith("node(", StringComparison.Ordinal)
                && !name.StartsWith("text(", StringComparison.Ordinal)
                && !name.StartsWith("comment(", StringComparison.Ordinal)
                && !name.StartsWith("processing-instruction(", StringComparison.Ordinal)
                && !name.StartsWith("document-node(", StringComparison.Ordinal)
                && !name.StartsWith("namespace-node(", StringComparison.Ordinal)
                && !name.StartsWith("element(", StringComparison.Ordinal)
                && !name.StartsWith("schema-element(", StringComparison.Ordinal)
                && !name.StartsWith("attribute(", StringComparison.Ordinal)
                && !name.StartsWith("schema-attribute(", StringComparison.Ordinal)
                && !name.StartsWith("root(", StringComparison.Ordinal))
            {
                throw new XsltException($"XTSE0340: '{name}' is not allowed in a pattern", GetSourceLocation(context));
            }

            // root() function used as a pattern step: matches any root node (a node with
            // no parent — document nodes and parentless elements). See W3C match-233.
            if (name == "root()")
            {
                steps.Add(new PatternStep
                {
                    Axis = Axis.Self,
                    NodeTest = new KindTest { Kind = XdmNodeKind.None },
                    DescendantSeparator = descendantSep,
                    Predicates = predicates,
                    IsRootFunction = true
                });
                continue;
            }

            var nodeTest = ParseNodeTest(name, context, isAttribute: axis == Axis.Attribute);

            // KindTest patterns like attribute() and namespace-node() imply their axis
            // only when no explicit axis was provided (e.g., bare "attribute()" → Axis.Attribute,
            // but "child::attribute()" keeps Axis.Child per XSLT spec §5.5.3)
            if (!explicitAxis)
            {
                if (nodeTest is KindTest { Kind: XdmNodeKind.Attribute })
                    axis = Axis.Attribute;
                else if (nodeTest is KindTest { Kind: XdmNodeKind.Namespace })
                    axis = Axis.Namespace;
                else if (nodeTest is KindTest { Kind: XdmNodeKind.Document })
                    // A lone document-node() pattern matches the document node itself
                    // (self axis), like "/". An explicit "child::document-node()" keeps
                    // the child axis and therefore never matches (a document node is
                    // never a child of anything) — see W3C match-048.
                    axis = Axis.Self;
            }

            // A kind test that names a type, or a declaration of the schema: the name and the
            // kind are matched as for any step, and the type by the expression that
            // `instance of` evaluates, with the schemas in scope. The type was read and not
            // used, so element(*, T) matched every element and schema-element(N) every N.
            var hasTypeTest = nodeTest is KindTest { TypeName: not null }
                || name.StartsWith("schema-element(", StringComparison.Ordinal)
                || name.StartsWith("schema-attribute(", StringComparison.Ordinal)
                || name.StartsWith("document-node(schema-element(", StringComparison.Ordinal)
                || (name.StartsWith("document-node(element(", StringComparison.Ordinal) && name.Contains(',', StringComparison.Ordinal));
            if (hasTypeTest)
                predicates.Insert(0, ParseExpression($". instance of {name}", context));

            steps.Add(new PatternStep
            {
                Axis = axis,
                NodeTest = nodeTest,
                DescendantSeparator = descendantSep,
                Predicates = predicates,
                HasTypeTest = hasTypeTest,
                KindTestPriority = KindTestPriority(name)
            });
        }

        return new PathPattern { Steps = steps };
    }


    /// <summary>
    /// The default priority of a pattern that is this one kind test (XSLT 3.0 §6.5), where it
    /// is not the one the node test alone gives: element(*, T) and attribute(*, T) are 0;
    /// element(E, T), attribute(A, T), schema-element(E) and schema-attribute(A) are 0.25; and
    /// document-node() around an element test is that test's. Null for any other node test.
    /// </summary>
    private static double? KindTestPriority(string test)
    {
        if (test.StartsWith("document-node(", StringComparison.Ordinal) && test.EndsWith(')'))
        {
            var inner = test["document-node(".Length..^1].Trim();
            return inner.Length == 0 ? null : KindTestPriority(inner) ?? ElementTestPriority(inner);
        }
        if (test.StartsWith("schema-element(", StringComparison.Ordinal)
            || test.StartsWith("schema-attribute(", StringComparison.Ordinal))
            return 0.25;
        if ((test.StartsWith("element(", StringComparison.Ordinal) || test.StartsWith("attribute(", StringComparison.Ordinal))
            && test.EndsWith(')') && test.Contains(',', StringComparison.Ordinal))
        {
            var open = test.IndexOf('(', StringComparison.Ordinal);
            return test[(open + 1)..test.IndexOf(',', StringComparison.Ordinal)].Trim() == "*" ? 0 : 0.25;
        }
        return null;
    }

    /// <summary>The priority of element() and element(E), inside document-node().</summary>
    private static double? ElementTestPriority(string test)
    {
        if (!test.StartsWith("element(", StringComparison.Ordinal) || !test.EndsWith(')'))
            return null;
        var inner = test["element(".Length..^1].Trim();
        return inner.Length == 0 || inner == "*" ? -0.5 : 0;
    }

    /// <summary>
    /// Parses an XPath/XQuery expression and resolves namespace prefixes in QNames
    /// using the XSLT element's namespace context.
    /// </summary>
    /// <summary>
    /// Parses an XPath expression, turning a bare parse failure into one that says which
    /// expression failed and where it lives in the stylesheet.
    /// </summary>
    /// <remarks>
    /// The raw parser message is written for someone reading an XPath in isolation: ANTLR
    /// reports "mismatched input '&lt;EOF&gt;' expecting {...}" followed by every token the
    /// grammar would have accepted. In a stylesheet that expands to hundreds of lines of
    /// generated XSLT, that names neither the attribute nor the module, and the expected-token
    /// list is long enough to bury the part that matters. Appending the expression text and its
    /// origin is what makes such a failure locatable without bisecting the stylesheet.
    /// The structured <see cref="PhoenixmlDb.XQuery.Parser.ParseError"/> list is preserved so
    /// callers reading line/column (the language server) are unaffected.
    /// </remarks>
    private XQueryExpression ParseXPathWithContext(string expression, System.Xml.Linq.XObject? origin)
    {
        try
        {
            // A type name in the expression (cast as t:size) takes its prefix from the in-scope
            // namespaces of the element the expression is on (XSLT 3.0 §5.3.3); the XPath parser
            // has no other way to know them and reported XPST0081 (xslt#316).
            var scope = origin switch
            {
                XElement e => e,
                System.Xml.Linq.XObject o => o.Parent,
                _ => null,
            };
            var parsed = scope != null && _expressionParser is ITypeNamespaceAwareExpressionParser aware
                ? aware.Parse(expression, prefix => prefix.Length == 0
                    // No prefix: the default namespace for elements and types, which is
                    // xpath-default-namespace (XSLT 3.0 §5.1.2).
                    ? GetXpathDefaultNamespace(scope)
                    : scope.GetNamespaceOfPrefix(prefix)?.NamespaceName)
                : _expressionParser.Parse(expression);
            parsed = CopyOfSequenceDistributor.Instance.Rewrite(parsed);
            // Where the module this expression is written in was read from: the URI the
            // document (or external entity) was loaded at, which xml:base does not change.
            // Every expression of a stylesheet is parsed here, so every one carries it, and a
            // load it makes is that module's wherever the expression comes to be evaluated: a
            // global variable, a key, a pattern, an accumulator rule, a parameter default.
            // Not on the parser's shared instances (`()`, `.`, `?`): one object stands for every
            // such expression in the process, so a stamp was a write to it from every module of
            // every stylesheet, at compile and at run time (a compiled stylesheet changed under
            // its transformations). Those expressions load nothing, so they need no module.
            if (!ReferenceEquals(parsed, PhoenixmlDb.XQuery.Ast.EmptySequence.Instance)
                && !ReferenceEquals(parsed, PhoenixmlDb.XQuery.Ast.ContextItemExpression.Instance)
                && !ReferenceEquals(parsed, PhoenixmlDb.XQuery.Ast.ArgumentPlaceholder.Instance))
                parsed.EmbeddedInModule = origin?.BaseUri ?? "";
            return parsed;
        }
        catch (PhoenixmlDb.XQuery.Parser.XQueryParseException ex)
        {
            var suffix = DescribeParseOrigin(expression, origin);
            if (ex.Errors.Count == 0)
                throw new PhoenixmlDb.XQuery.Parser.XQueryParseException(ex.Message + suffix);
            var enriched = new List<PhoenixmlDb.XQuery.Parser.ParseError>(ex.Errors.Count)
            {
                new(ex.Errors[0].Message + suffix, ex.Errors[0].Line, ex.Errors[0].Column),
            };
            for (var i = 1; i < ex.Errors.Count; i++)
                enriched.Add(ex.Errors[i]);
            throw new PhoenixmlDb.XQuery.Parser.XQueryParseException(enriched);
        }
    }


    private XQueryExpression ParseExpression(string expression, XElement context)
    {
        var expr = ParseXPathWithContext(expression, context);
        ResolveExpressionNamespaces(expr, context);
        AttachXsltSourceLocation(expr, context);
        return expr;
    }


    /// <summary>
    /// Parses an XPath expression using the current namespace context (_nsContext).
    /// This is the primary method for parsing expressions within XSLT instructions.
    /// </summary>
    /// <remarks>
    /// When <paramref name="sourceAttribute"/> is supplied, the parser shifts every
    /// sub-expression's <see cref="SourceLocation"/> from being xpath-string-relative
    /// (line/col within the inline XPath text) to being XSLT-file-absolute. This is
    /// the Phase D1 source-location-audit fix: prior to this, an error inside
    /// <c>select="foo[bad-syntax"</c> would report the column WITHIN the XPath
    /// (e.g. 14), not the column in the actual stylesheet (e.g. 35) — useless for
    /// LSP diagnostics that need to squiggle the offending token.
    /// </remarks>
    private XQueryExpression ParseExpr(string expression, System.Xml.Linq.XAttribute? sourceAttribute = null)
    {
        var expr = ParseXPathWithContext(expression, (System.Xml.Linq.XObject?)sourceAttribute ?? _nsContext);
        if (_nsContext != null)
        {
            ResolveExpressionNamespaces(expr, _nsContext);
            // When sourceAttribute is supplied, the more-precise shift below sets both
            // Module and absolute file coordinates on every sub-expression; the legacy
            // AttachXsltSourceLocation only stamps Module on the top-level expression
            // and leaves child line/col xpath-relative.
            if (sourceAttribute == null)
                AttachXsltSourceLocation(expr, _nsContext);
        }
        if (sourceAttribute != null)
            ShiftExpressionLocationsToFileAbsolute(expr, sourceAttribute);
        return expr;
    }


    /// <summary>
    /// Like <see cref="ParseExpr(string, System.Xml.Linq.XAttribute?)"/> but with an
    /// explicit base position — used by AVT (D2) and inline-expression (D3) parsers
    /// where the inner XPath starts at an offset INSIDE the attribute value (not at
    /// the start). Caller supplies the absolute file position of the inner XPath's
    /// first character plus the module URI.
    /// </summary>
    private XQueryExpression ParseExprAt(string expression, int absoluteLine, int absoluteColumn, string? moduleUri)
    {
        var expr = ParseXPathWithContext(expression, _nsContext);
        if (_nsContext != null)
            ResolveExpressionNamespaces(expr, _nsContext);
        ShiftExpressionLocationsAt(expr, absoluteLine, absoluteColumn, moduleUri);
        return expr;
    }


    /// <summary>
    /// Walks an XQuery expression tree and resolves namespace prefixes on
    /// VariableReference and FunctionCallExpression QNames.
    /// </summary>
    private static void ResolveExpressionNamespaces(XQueryExpression expr, XElement context)
    {
        // Traversal comes from XQueryExpressionWalker, which descends into every composite node kind.
        // This was a hand-written switch that knew 20 of the 65 kinds: a name test under any other — a
        // some/every binding or satisfies clause, switch, typeswitch, try/catch, a map or array
        // constructor, a lookup — was never bound to its namespace, so a prefixed step matched only
        // no-namespace nodes and quietly selected nothing (e.g. `some $e in nem:x satisfies …` was
        // always false). Found by the Schematron conformance harness against the state EMS schematrons.
        if (expr is not null)
        {
            new StylesheetNamespaceResolver(context).Walk(expr);
            ExpressionNamespaces.Record(expr, context);
        }
    }

    /// <summary>Binds prefixed names in an XPath expression to the stylesheet element's in-scope namespaces.</summary>
    private sealed class StylesheetNamespaceResolver(XElement context) : XQueryExpressionWalker
    {
        public override void Walk(XQueryExpression expr)
        {
            if (expr is not null)
                base.Walk(expr);
        }

        public override object? VisitVariableReference(VariableReference vr)
        {
            if (!string.IsNullOrEmpty(vr.Name.Prefix) && vr.Name.Namespace == NamespaceId.None)
                vr.Name = ResolveXPathQName(vr.Name);
            // EQName variable references: resolve ExpandedNamespace to NamespaceId so
            // Dictionary lookup matches the declared variable's QName (record struct equality)
            else if (vr.Name.ExpandedNamespace != null && vr.Name.Namespace == NamespaceId.None)
                vr.Name = ParseQName($"Q{{{vr.Name.ExpandedNamespace}}}{vr.Name.LocalName}", context);
            return null;
        }

        public override object? VisitFunctionCallExpression(FunctionCallExpression fc)
        {
            if (!string.IsNullOrEmpty(fc.Name.Prefix) && fc.Name.Namespace == NamespaceId.None)
                fc.Name = ResolveXPathQName(fc.Name);
            return base.VisitFunctionCallExpression(fc);
        }

        // A named function reference too (xpath:system-property#1): its prefix was left to the
        // runtime, which resolves only the predeclared ones, so in a static expression the
        // reference was XPST0017 under any other prefix bound to the same namespace.
        public override object? VisitNamedFunctionRef(NamedFunctionRef nf)
        {
            if (!string.IsNullOrEmpty(nf.Name.Prefix) && nf.Name.Namespace == NamespaceId.None)
                nf.Name = ResolveXPathQName(nf.Name);
            return base.VisitNamedFunctionRef(nf);
        }

        /// <summary>
        /// Binds a prefixed function or variable name in an XPath expression to the stylesheet element's in-scope
        /// namespaces, raising XPST0081 when the prefix is not declared there (xslt#109).
        /// </summary>
        /// <remarks>
        /// XSLT predeclares no prefixes for XPath: <c>fn</c>, <c>xs</c>, <c>math</c> and the rest must be declared
        /// on the stylesheet, while unprefixed function names use the default function namespace (W3C namespace-6202,
        /// "Namespace fn is not predeclared"). This walker used to leave an undeclared prefix that XQuery predeclares
        /// to the XQuery layer, which resolved it, so <c>fn:current-dateTime()</c> with no <c>xmlns:fn</c> ran instead
        /// of failing. Before the full walker it raised XTSE0280, which is the code for a QName in an XSLT attribute,
        /// not in an XPath expression.
        /// </remarks>
        private QName ResolveXPathQName(QName name)
        {
            if (context.GetNamespaceOfPrefix(name.Prefix!) is null)
                throw new XsltException(
                    $"XPST0081: Namespace prefix '{name.Prefix}' in '{name.Prefix}:{name.LocalName}' has not been declared",
                    GetSourceLocation(context));
            return ParseQName($"{name.Prefix}:{name.LocalName}", context);
        }

        public override object? VisitStepExpression(StepExpression se)
        {
            if (se.NodeTest is NameTest nt)
            {
                if (!string.IsNullOrEmpty(nt.Prefix) && nt.Prefix != "*" && nt.NamespaceUri == null)
                {
                    // Resolve explicit prefix to URI
                    var ns = context.GetNamespaceOfPrefix(nt.Prefix)?.NamespaceName;
                    if (ns != null)
                        nt.NamespaceUri = ns;
                    else if (!IsBackwardsCompatible(context))
                        throw new XsltException($"XPST0081: Namespace prefix '{nt.Prefix}' has not been declared");
                    // In backwards-compatible mode (XSLT 1.0), leave prefix unresolved —
                    // error deferred to runtime per XSLT §3.12
                }
                else if (nt.Prefix == null && nt.NamespaceUri == null && !nt.IsLocalNameWildcard
                         && se.Axis != Axis.Attribute && se.Axis != Axis.Namespace)
                {
                    // Apply xpath-default-namespace for unprefixed element name tests
                    var xdn = GetXpathDefaultNamespace(context);
                    if (xdn != null)
                        nt.NamespaceUri = xdn;
                }
            }
            else if (se.NodeTest is KindTest kindTest)
            {
                ResolveKindTestPrefix(kindTest);
                // document-node(element(x:report)): the element test inside is matched against
                // the document element since xquery#282, and its prefix was left unresolved, so
                // /self::document-node(element(x:report)) matched nothing while
                // `. instance of document-node(element(x:report))` was true (xquery#292).
                if (kindTest.DocumentInnerTest is KindTest inner)
                    ResolveKindTestPrefix(inner);
            }
            return base.VisitStepExpression(se);
        }

        /// <summary>
        /// element(x:foo) / attribute(x:foo) name test — the XQuery parser leaves the prefix
        /// unresolved for XSLT callers (it can't see the stylesheet's namespaces). Resolve it here
        /// against the XSLT element's in-scope namespaces, mirroring the NameTest case. Martin
        /// Honnen 2026-07-30: self::attribute(x:expand-text). Element/attribute kind tests default
        /// to NO namespace (not the xpath-default-namespace), so an unprefixed name is left as-is.
        /// </summary>
        private void ResolveKindTestPrefix(KindTest kindTest)
        {
            if (kindTest.Name is not NameTest ktName || ktName.NamespaceUri != null || ktName.Prefix == "*")
                return;
            if (string.IsNullOrEmpty(ktName.Prefix))
            {
                // element(elem): an unprefixed element name takes xpath-default-namespace, as the
                // same name in a plain step does (XSLT 3.0 §5.1.2). It matched only no-namespace
                // elements (W3C xpath-default-namespace-0702). attribute(name) does not take it.
                if (kindTest.Kind == XdmNodeKind.Element && !ktName.IsLocalNameWildcard
                    && GetXpathDefaultNamespace(context) is { } xdn)
                    ktName.NamespaceUri = xdn;
                return;
            }
            var ktNs = context.GetNamespaceOfPrefix(ktName.Prefix)?.NamespaceName;
            if (ktNs != null)
                ktName.NamespaceUri = ktNs;
            else if (!IsBackwardsCompatible(context))
                throw new XsltException($"XPST0081: Namespace prefix '{ktName.Prefix}' has not been declared");
        }

        public override object? VisitInstanceOfExpression(InstanceOfExpression inst)
        {
            var result = base.VisitInstanceOfExpression(inst);
            ValidateUnprefixedTypeName(inst.TargetType, context);
            return result;
        }

        public override object? VisitCastExpression(CastExpression cast)
        {
            var result = base.VisitCastExpression(cast);
            ValidateUnprefixedTypeName(cast.TargetType, context);
            return result;
        }

        public override object? VisitCastableExpression(CastableExpression castable)
        {
            var result = base.VisitCastableExpression(castable);
            ValidateUnprefixedTypeName(castable.TargetType, context);
            return result;
        }

        public override object? VisitTreatExpression(TreatExpression treat)
        {
            var result = base.VisitTreatExpression(treat);
            ValidateUnprefixedTypeName(treat.TargetType, context);
            return result;
        }
    }


    /// <summary>
    /// The type name of element(N, T), and whether T is followed by "?"
    /// (element(N, T?) admits a nilled element). The type was dropped, so element(*, xs:integer)
    /// accepted any element (W3C error-0570b). Only a prefixed or Q{} name is taken: an
    /// unprefixed one needs the schema state of the stylesheet, and keeps the old, untyped test.
    /// </summary>
    private static (Xdm.XdmTypeName? Type, bool Nillable) KindTestTypeName(string inner, int commaIdx, XElement? context)
    {
        if (commaIdx < 0)
            return (null, false);
        var typePart = inner[(commaIdx + 1)..].Trim();
        var nillable = typePart.EndsWith('?');
        if (nillable)
            typePart = typePart[..^1].TrimEnd();
        if (!typePart.StartsWith("Q{", StringComparison.Ordinal) && !typePart.Contains(':', StringComparison.Ordinal))
            return (null, false);
        var (local, uri) = SplitPrefixedName(typePart, context);
        if (uri is null || local.Length == 0)
            return (null, false);
        var ns = uri == "http://www.w3.org/2001/XMLSchema"
            ? NamespaceId.Xsd
            : XQuery.XsdSchemaProvider.TypeNamespaceId(uri);
        return (new Xdm.XdmTypeName(ns, local), nillable);
    }

    // Schema type names recorded while parsing, of every module; given to the principal
    // stylesheet when the parse ends.
    private readonly List<(string NamespaceUri, string LocalName, SourceLocation? Location)> _schemaTypeReferences = [];

    // Whether a module this parser read (or a package it used) has disable-output-escaping="yes".
    private bool _usesDisableOutputEscaping;

    // Atomic or union type names an `as` type names that are not built in (as="my:t", as="t"),
    // of every module: each must be a simple type of the schemas in scope, which are known only
    // once the imports are loaded (XPST0051, XPath 3.1 §2.5.4).
    private readonly List<(string NamespaceUri, string LocalName, SourceLocation? Location)> _atomicTypeReferences = [];

    /// <summary>
    /// The XSD built-in type names. An xs: name outside this set names no type at all, so a
    /// SequenceType that uses it is XPST0051 whatever the schemas (Saxon: "Unknown atomic type").
    /// </summary>
    private static readonly HashSet<string> XsdBuiltInTypeNames = new(StringComparer.Ordinal)
    {
        "anyType", "anySimpleType", "anyAtomicType", "untyped", "untypedAtomic", "error", "numeric",
        "string", "normalizedString", "token", "language", "NMTOKEN", "NMTOKENS", "Name", "NCName",
        "ID", "IDREF", "IDREFS", "ENTITY", "ENTITIES", "boolean", "decimal", "integer",
        "nonPositiveInteger", "negativeInteger", "long", "int", "short", "byte", "nonNegativeInteger",
        "unsignedLong", "unsignedInt", "unsignedShort", "unsignedByte", "positiveInteger", "float",
        "double", "duration", "yearMonthDuration", "dayTimeDuration", "dateTime", "dateTimeStamp",
        "time", "date", "gYearMonth", "gYear", "gMonthDay", "gDay", "gMonth", "hexBinary",
        "base64Binary", "anyURI", "QName", "NOTATION",
    };

    /// <summary>
    /// Records the schema type an element(*, T) or attribute(*, T) type names, outside the XML
    /// Schema namespace, so it can be checked once the schema imports are loaded. The type
    /// annotation holds only a namespace id, so the URI is taken from the text again.
    /// </summary>
    private void RecordSchemaTypeReference(XdmSequenceType parsed, string text, XElement context)
    {
        if (parsed.TypeAnnotation is not { } type || type.Namespace == NamespaceId.Xsd)
            return;
        var open = text.IndexOf('(', StringComparison.Ordinal);
        var close = text.LastIndexOf(')');
        var comma = open < 0 ? -1 : text.IndexOf(',', open);
        if (comma < 0 || close < comma)
            return;
        var typePart = text[(comma + 1)..close].Trim().TrimEnd('?').TrimEnd();
        var (local, uri) = SplitPrefixedName(typePart, context);
        if (uri is null || local.Length == 0)
            return;
        _schemaTypeReferences.Add((uri, local, GetSourceLocation(context)));
    }

    private XdmSequenceType ParseSequenceType(string type, XElement? context = null)
    {
        // Whitespace around a SequenceType is allowed, and the indicator tests below read the
        // last character: as="(function(xs:double) as xs:double)* " lost its occurrence and its
        // function signature to the trailing space (W3C higher-order-functions-066).
        type = type.Trim();
        // Simplified - would use full type parser
        var occurrence = Occurrence.ExactlyOne;

        // Strip occurrence indicator (* + ?) from end, but only if it's at the top level
        // (not inside nested parentheses). e.g., "map(*)" — the * is inside parens.
        // "map(xs:string, element()?)" — the ? is inside parens (part of value type).
        // "element()?" — the ? IS a top-level occurrence indicator.
        {
            var lastChar = type.Length > 0 ? type[^1] : '\0';
            if (lastChar is '*' or '+' or '?')
            {
                // Check if the indicator is at top-level (paren depth 0)
                int depth = 0;
                for (int oi = 0; oi < type.Length - 1; oi++)
                {
                    if (type[oi] == '(') depth++;
                    else if (type[oi] == ')') depth--;
                }
                if (depth == 0)
                {
                    // Also check it's not part of the type name: map(*), function(*)
                    var prevChar = type.Length >= 2 ? type[^2] : '\0';
                    if (lastChar == '*' && prevChar == '(')
                    {
                        // map(*), function(*), array(*) — not an occurrence indicator
                    }
                    else if (lastChar == '?')
                    {
                        // element()? at depth 0 is occurrence; (?)" should not match
                        if (!type.EndsWith("(?)", StringComparison.Ordinal))
                        {
                            occurrence = Occurrence.ZeroOrOne;
                            type = type[..^1].Trim();
                        }
                    }
                    else if (lastChar == '*')
                    {
                        occurrence = Occurrence.ZeroOrMore;
                        type = type[..^1].Trim();
                    }
                    else if (lastChar == '+')
                    {
                        occurrence = Occurrence.OneOrMore;
                        type = type[..^1].Trim();
                    }
                }
            }
        }

        // Normalize internal whitespace: "element ()" → "element()", "document-node ()" → "document-node()"
        type = System.Text.RegularExpressions.Regex.Replace(type.Trim(), @"\s*\(\s*\)", "()");
        type = System.Text.RegularExpressions.Regex.Replace(type, @"\s*\(\s*\*\s*\)", "(*)");

        // Strip outer parentheses: "(function(...) as ...)" → "function(...) as ..."
        // Only strip when the parens are truly wrapping the whole type (balanced)
        while (type.StartsWith('(') && type.EndsWith(')'))
        {
            // Verify the opening paren matches the closing one (not an inner group)
            int depth = 0;
            bool isWrap = true;
            for (int pi = 0; pi < type.Length - 1; pi++)
            {
                if (type[pi] == '(') depth++;
                else if (type[pi] == ')') depth--;
                if (depth == 0) { isWrap = false; break; }
            }
            if (isWrap)
                type = type[1..^1].Trim();
            else
                break;
        }

        // Apply xpath-default-namespace: when set to the XSD namespace, unprefixed atomic type
        // names (like "double") should be resolved as "xs:double". Per XSLT 3.0 spec section 5.2,
        // xpath-default-namespace applies to type names in SequenceType syntax.
        // Set where the steps below rewrite a type to the "xs:" spelling of a type they know to be
        // in the XSD namespace; the stylesheet's own binding of xs, if any, then plays no part.
        var spelledAsSchemaType = false;
        if (context != null && !type.Contains(':', StringComparison.Ordinal) && !type.Contains('(', StringComparison.Ordinal))
        {
            var xdn = GetXpathDefaultNamespace(context);
            if (xdn == "http://www.w3.org/2001/XMLSchema")
            {
                type = "xs:" + type;
                spelledAsSchemaType = true;
            }
        }

        // Normalize any namespace prefix bound to the XSD namespace to the canonical "xs:"
        // so the type-name switch (keyed on "xs:") recognizes it. A stylesheet may bind e.g.
        // xmlns:xsd="http://www.w3.org/2001/XMLSchema" and write as="xsd:string" (attr/as-0116);
        // without this the type resolved to item() and `instance of` checks were wrong.
        if (context != null && !type.Contains('(', StringComparison.Ordinal))
        {
            var colon = type.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0)
            {
                var prefix = type[..colon];
                if (prefix != "xs"
                    && context.GetNamespaceOfPrefix(prefix)?.NamespaceName == "http://www.w3.org/2001/XMLSchema")
                {
                    type = "xs:" + type[(colon + 1)..];
                    spelledAsSchemaType = true;
                }
            }
        }

        // A type that a schema defines (as="my:partNumber"): an atomic type the schema provider
        // knows, as XQuery's sequence types hold it. It was taken for item(), so the value kept
        // the nodes it was selected as, and `$v instance of my:partNumber` was false. The prefix
        // xs is no exception: with xmlns:xs="urn:x", as="xs:integer" names Q{urn:x}integer, which
        // an imported schema may declare (else XPST0051); it was read as the built-in type by its
        // spelling (BUGS.md #135).
        if (context != null && !spelledAsSchemaType && !type.Contains('(', StringComparison.Ordinal)
            && type.IndexOf(':', StringComparison.Ordinal) is > 0 and var typeColon
            && context.GetNamespaceOfPrefix(type[..typeColon]) is { } typeNamespace
            && typeNamespace.NamespaceName.Length > 0
            && typeNamespace.NamespaceName != "http://www.w3.org/2001/XMLSchema")
        {
            _atomicTypeReferences.Add((typeNamespace.NamespaceName, type[(typeColon + 1)..], GetSourceLocation(context)));
            return new XdmSequenceType
            {
                ItemType = ItemType.AnyAtomicType,
                Occurrence = occurrence,
                SchemaTypeNamespace = typeNamespace.NamespaceName,
                SchemaTypeLocalName = type[(typeColon + 1)..],
            };
        }

        // An unprefixed type name (as="u6") is in the xpath-default-namespace, by default no
        // namespace (XSLT 3.0 §5.1.2); one the schema defines. It was taken for item(), so two
        // different union types compared as the same type and an override that changed the type
        // of a variable was accepted (W3C override-v-006).
        if (context != null && type.Length > 0 && !type.Contains('(', StringComparison.Ordinal)
            && !type.Contains(':', StringComparison.Ordinal) && !type.Contains('{', StringComparison.Ordinal)
            && System.Xml.XmlConvert.IsNCNameChar(type[0]) && !char.IsDigit(type[0])
            && type.All(System.Xml.XmlConvert.IsNCNameChar))
        {
            var defaultNamespace = GetXpathDefaultNamespace(context) ?? "";
            if (defaultNamespace != "http://www.w3.org/2001/XMLSchema")
            {
                _atomicTypeReferences.Add((defaultNamespace, type, GetSourceLocation(context)));
                return new XdmSequenceType
                {
                    ItemType = ItemType.AnyAtomicType,
                    Occurrence = occurrence,
                    SchemaTypeNamespace = defaultNamespace,
                    SchemaTypeLocalName = type,
                };
            }
        }

        // Handle parameterized map types: map(xs:string, xs:boolean)
        if (type.StartsWith("map(", StringComparison.Ordinal) && type.EndsWith(')') && type != "map(*)")
        {
            var inner = type[4..^1].Trim(); // content between "map(" and ")"
            var commaIdx = inner.IndexOf(',', StringComparison.Ordinal);
            if (commaIdx > 0)
            {
                var keyTypeStr = inner[..commaIdx].Trim();
                var valueTypeStr = inner[(commaIdx + 1)..].Trim();
                var keyType = ParseAtomicItemType(keyTypeStr);
                var valueType = ParseAtomicItemType(valueTypeStr);
                // The two names are read above without the schemas; an unknown one is XPST0051 as
                // anywhere else in a SequenceType (as="map(xs:string, nosuch)" was accepted).
                _ = ParseSequenceType(keyTypeStr, context);
                _ = ParseSequenceType(valueTypeStr, context);
                return new XdmSequenceType
                {
                    ItemType = ItemType.Map,
                    Occurrence = occurrence,
                    MapKeyType = keyType,
                    MapValueType = valueType
                };
            }
        }

        // Handle empty-sequence() — must return before the itemType switch
        if (type == "empty-sequence()")
        {
            return new XdmSequenceType { ItemType = ItemType.Item, Occurrence = Occurrence.Zero };
        }

        // Handle element(name) or element(name, type) or element(*, type) — named element type test.
        // Routed through SplitPrefixedName so EQName syntax (Q{ns}local) parses correctly:
        // the previous local-only split-on-':' handler swallowed the namespace URI's colon
        // (turning Q{urn:expected}root into ElementName="expected}root" with no namespace).
        // processing-instruction(target). The switch below matches the UNNAMED spelling
        // exactly, so the named form fell to its `_ => ItemType.Item` default. That is not a
        // harmless approximation for a global: needsNodeOrphan tests for
        // ItemType.ProcessingInstruction, an Item does not match it, and the binding drops to
        // the legacy route that wraps the node in a DOCUMENT — so
        // `<xsl:variable as="processing-instruction(p)">` held a document, not a PI.
        // element(name) and attribute(name) already have their own branches below for exactly
        // this reason; this is the same gap for the third named kind test.
        if (type.StartsWith("processing-instruction(", StringComparison.Ordinal)
            && type.EndsWith(')') && type != "processing-instruction()")
        {
            return new XdmSequenceType
            {
                ItemType = ItemType.ProcessingInstruction,
                Occurrence = occurrence
            };
        }

        if (type.StartsWith("element(", StringComparison.Ordinal) && type.EndsWith(')')  &&
            type != "element()" && type != "element(*)")
        {
            var inner = type[8..^1].Trim();
            var commaIdx = inner.IndexOf(',', StringComparison.Ordinal);
            var namePart = commaIdx >= 0 ? inner[..commaIdx].Trim() : inner;
            if (namePart == "*" || string.IsNullOrEmpty(namePart))
            {
                var (anyElementType, anyElementNillable) = KindTestTypeName(inner, commaIdx, context);
                return new XdmSequenceType
                {
                    ItemType = ItemType.Element, Occurrence = occurrence,
                    TypeAnnotation = anyElementType, TypeAnnotationNillable = anyElementNillable,
                };
            }
            var (localName, nsUri) = SplitPrefixedName(namePart, context);
            var (elementType, elementNillable) = KindTestTypeName(inner, commaIdx, context);
            return new XdmSequenceType
            {
                ItemType = ItemType.Element,
                Occurrence = occurrence,
                ElementName = localName,
                ElementNamespace = nsUri ?? UnprefixedElementNamespaceOf(namePart, context),
                TypeAnnotation = elementType,
                TypeAnnotationNillable = elementNillable,
            };
        }

        // Handle document-node(element(name)) or document-node(element(name, type)) — document with named element test
        if (type.StartsWith("document-node(element(", StringComparison.Ordinal) && type.EndsWith("))", StringComparison.Ordinal))
        {
            var inner = type[22..^2].Trim();
            // Handle document-node(element(name, type)) — extract just the name part
            var commaIdx2 = inner.IndexOf(',', StringComparison.Ordinal);
            if (commaIdx2 >= 0)
                inner = inner[..commaIdx2].Trim();
            if (inner == "*" || inner.Length == 0)
                return new XdmSequenceType { ItemType = ItemType.Document, Occurrence = occurrence };
            var (docLocal, docNs) = SplitPrefixedName(inner, context);
            // The element's namespace is held by the inner element type; only the local name was
            // kept, so document-node(element(p:d)) took a d of any namespace.
            return new XdmSequenceType
            {
                ItemType = ItemType.Document,
                Occurrence = occurrence,
                DocumentElementName = docLocal,
                DocumentElementType = new XdmSequenceType
                {
                    ItemType = ItemType.Element,
                    Occurrence = Occurrence.ExactlyOne,
                    ElementName = docLocal,
                    ElementNamespace = docNs ?? UnprefixedElementNamespaceOf(inner, context),
                },
            };
        }

        // Handle attribute(name) or attribute(name, type) or attribute(*, type) — named attribute type test
        if (type.StartsWith("attribute(", StringComparison.Ordinal) && type.EndsWith(')')  &&
            type != "attribute()" && type != "attribute(*)")
        {
            var inner = type[10..^1].Trim();
            var commaIdx3 = inner.IndexOf(',', StringComparison.Ordinal);
            var namePart = commaIdx3 >= 0 ? inner[..commaIdx3].Trim() : inner;
            // The type of attribute(N, T) is checked as for element(N, T). It was not read while an
            // attribute made by xsl:attribute type="T" inside an element under construction lost
            // its annotation (xslt#439).
            var (attributeType, _) = KindTestTypeName(inner, commaIdx3, context);
            if (namePart == "*" || string.IsNullOrEmpty(namePart))
                return new XdmSequenceType { ItemType = ItemType.Attribute, Occurrence = occurrence, TypeAnnotation = attributeType };
            var (attrLocal, attrNs) = SplitPrefixedName(namePart, context);
            return new XdmSequenceType
            {
                ItemType = ItemType.Attribute,
                Occurrence = occurrence,
                AttributeName = attrLocal,
                AttributeNamespace = attrNs,
                TypeAnnotation = attributeType,
            };
        }

        // Handle schema-element(name) — schema-aware element test. The provider
        // supplies substitution-group / type-annotation matching at runtime.
        if (type.StartsWith("schema-element(", StringComparison.Ordinal) && type.EndsWith(')'))
        {
            var inner = type["schema-element(".Length..^1].Trim();
            var (localName, nsUri) = SplitPrefixedName(inner, context);
            return new XdmSequenceType
            {
                ItemType = ItemType.SchemaElement,
                Occurrence = occurrence,
                SchemaElementName = localName,
                SchemaElementNamespace = nsUri,
            };
        }

        // Handle schema-attribute(name)
        if (type.StartsWith("schema-attribute(", StringComparison.Ordinal) && type.EndsWith(')'))
        {
            var inner = type["schema-attribute(".Length..^1].Trim();
            var (localName, nsUri) = SplitPrefixedName(inner, context);
            return new XdmSequenceType
            {
                ItemType = ItemType.SchemaAttribute,
                Occurrence = occurrence,
                SchemaAttributeName = localName,
                SchemaAttributeNamespace = nsUri,
            };
        }

        // Handle parameterized array(TYPE) and map(KEY, VALUE) forms
        if (type.StartsWith("array(", StringComparison.Ordinal) && type.EndsWith(')'))
        {
            // The member type is not kept, but an unknown type name in it is XPST0051 as
            // anywhere else in a SequenceType (as="array(nosuch)" was accepted, xslt#550).
            var member = type[6..^1].Trim();
            if (member.Length > 0 && member != "*")
                _ = ParseSequenceType(member, context);
            return new XdmSequenceType { ItemType = ItemType.Array, Occurrence = occurrence };
        }
        if (type.StartsWith("map(", StringComparison.Ordinal) && type.EndsWith(')'))
            return new XdmSequenceType { ItemType = ItemType.Map, Occurrence = occurrence };

        // Handle function types: function(*), function(T1, T2, ...) as ReturnType
        if (type.StartsWith("function(", StringComparison.Ordinal) && type != "function(*)")
        {
            // Find matching closing paren for the parameter list (start after opening '(' at index 8)
            int depth = 0;
            int closeIdx = -1;
            for (int fi = 9; fi < type.Length; fi++)
            {
                if (type[fi] == '(') depth++;
                else if (type[fi] == ')')
                {
                    if (depth == 0) { closeIdx = fi; break; }
                    depth--;
                }
            }
            if (closeIdx > 0)
            {
                var paramsPart = type[9..closeIdx].Trim();
                var afterParen = type[(closeIdx + 1)..].Trim();
                if (paramsPart.Length > 0)
                {
                    // Has parameter types — return type is required (XPST0003)
                    if (!afterParen.StartsWith("as ", StringComparison.OrdinalIgnoreCase))
                        throw new XsltException("XPST0003: Function type with parameter types requires 'as ReturnType'");

                    // Parse parameter types
                    var paramTypes = ParseFunctionParameterTypes(paramsPart, context);
                    // Parse return type (skip "as ")
                    var returnTypeStr = afterParen[3..].Trim();
                    var returnType = ParseSequenceType(returnTypeStr, context);

                    return new XdmSequenceType
                    {
                        ItemType = ItemType.Function,
                        Occurrence = occurrence,
                        FunctionParameterTypes = paramTypes,
                        FunctionReturnType = returnType
                    };
                }
                // function() as ReturnType — zero-arity typed function
                if (afterParen.StartsWith("as ", StringComparison.OrdinalIgnoreCase))
                {
                    var returnTypeStr = afterParen[3..].Trim();
                    var returnType = ParseSequenceType(returnTypeStr, context);
                    return new XdmSequenceType
                    {
                        ItemType = ItemType.Function,
                        Occurrence = occurrence,
                        FunctionParameterTypes = Array.Empty<XdmSequenceType>(),
                        FunctionReturnType = returnType
                    };
                }
                return new XdmSequenceType { ItemType = ItemType.Function, Occurrence = occurrence };
            }
        }

        // An xs: name that is not an XSD built-in type names no type (as="xs:nosuch"). It fell to
        // the switch's item() default, so any value was accepted (xslt#550).
        if (type.StartsWith("xs:", StringComparison.Ordinal) && !type.Contains('(', StringComparison.Ordinal)
            && !XsdBuiltInTypeNames.Contains(type[3..]))
        {
            throw new XsltException(
                $"XPST0051: {type} is not an XSD built-in type", context is null ? null : GetSourceLocation(context));
        }

        var itemType = type switch
        {
            "item()" => ItemType.Item,
            "node()" => ItemType.Node,
            "element()" or "element(*)" => ItemType.Element,
            "attribute()" or "attribute(*)" => ItemType.Attribute,
            "text()" => ItemType.Text,
            "document-node()" => ItemType.Document,
            "comment()" => ItemType.Comment,
            "processing-instruction()" => ItemType.ProcessingInstruction,
            "namespace-node()" => ItemType.Node,
            "xs:string" => ItemType.String,
            "xs:integer" => ItemType.Integer,
            "xs:decimal" => ItemType.Decimal,
            "xs:double" => ItemType.Double,
            "xs:float" => ItemType.Float,
            "xs:boolean" => ItemType.Boolean,
            "xs:date" => ItemType.Date,
            "xs:dateTime" => ItemType.DateTime,
            // Derived from xs:dateTime (a timezone is required). It fell to item(), so
            // as="xs:dateTimeStamp" took any value, 1 and 'abc' among them.
            "xs:dateTimeStamp" => ItemType.DateTime,
            "xs:time" => ItemType.Time,
            "xs:anyAtomicType" => ItemType.AnyAtomicType,
            "xs:untypedAtomic" => ItemType.UntypedAtomic,
            "xs:anyURI" => ItemType.AnyUri,
            "xs:QName" => ItemType.QName,
            "xs:duration" => ItemType.Duration,
            "xs:yearMonthDuration" => ItemType.YearMonthDuration,
            "xs:dayTimeDuration" => ItemType.DayTimeDuration,
            "xs:gYearMonth" => ItemType.GYearMonth,
            "xs:gYear" => ItemType.GYear,
            "xs:gMonthDay" => ItemType.GMonthDay,
            "xs:gDay" => ItemType.GDay,
            "xs:gMonth" => ItemType.GMonth,
            "xs:hexBinary" => ItemType.HexBinary,
            "xs:base64Binary" => ItemType.Base64Binary,
            // Derived string types — all subtypes of xs:string
            "xs:normalizedString" or "xs:token" or "xs:language" or "xs:NMTOKEN"
                or "xs:Name" or "xs:NCName" or "xs:ID" or "xs:IDREF" or "xs:ENTITY" => ItemType.String,
            // Derived integer types — all subtypes of xs:integer
            "xs:long" or "xs:int" or "xs:short" or "xs:byte"
                or "xs:nonNegativeInteger" or "xs:positiveInteger"
                or "xs:nonPositiveInteger" or "xs:negativeInteger"
                or "xs:unsignedLong" or "xs:unsignedInt" or "xs:unsignedShort" or "xs:unsignedByte" => ItemType.Integer,
            "xs:NOTATION" => ItemType.AnyAtomicType,
            "map(*)" => ItemType.Map,
            "array(*)" => ItemType.Array,
            "function(*)" => ItemType.Function,
            _ => ItemType.Item
        };

        // A derived built-in type keeps its name: xs:int is checked and cast as xs:int, not as
        // the xs:integer it was reduced to (a parameter as="xs:int" held a plain integer, and
        // `$p instance of xs:int` was false). The checks of the XQuery engine read these two.
        if (type.StartsWith("xs:", StringComparison.Ordinal) && DerivedBuiltInTypes.Contains(type[3..]))
        {
            var local = type[3..];
            return new XdmSequenceType
            {
                ItemType = itemType,
                Occurrence = occurrence,
                LocalTypeName = local,
                DerivedIntegerType = itemType == ItemType.Integer ? local : null,
            };
        }

        return new XdmSequenceType { ItemType = itemType, Occurrence = occurrence };
    }

    private static readonly HashSet<string> DerivedBuiltInTypes = new(StringComparer.Ordinal)
    {
        "normalizedString", "token", "language", "NMTOKEN", "Name", "NCName", "ID", "IDREF", "ENTITY",
        "long", "int", "short", "byte", "nonNegativeInteger", "positiveInteger", "nonPositiveInteger",
        "negativeInteger", "unsignedLong", "unsignedInt", "unsignedShort", "unsignedByte",
        "dateTimeStamp",
    };


    private static string? GetLiteralAvtValue(XsltAttributeValueTemplate avt)
    {
        if (avt.Parts.Count == 1 && avt.Parts[0] is AvtLiteral lit)
            return lit.Value;
        return null;
    }

}
