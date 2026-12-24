using System.Text;
using System.Xml;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xdm.Serialization;
using PhoenixmlDb.Xslt.Engine;
using PhoenixmlDb.XQuery;
using PhoenixmlDb.XQuery.Functions;
using XQueryException = PhoenixmlDb.XQuery.Functions.XQueryException;

namespace PhoenixmlDb.Xslt;

/// <summary>
/// Implements <see cref="ITransformProvider"/> using the public <see cref="XsltTransformer"/> API,
/// enabling fn:transform() from XQuery to run XSLT transformations.
/// </summary>
public sealed class XsltTransformProvider : ITransformProvider
{
    /// <summary>
    /// Optional pre-fetched contents for URIs that <c>stylesheet-location</c> would otherwise
    /// need to fetch over HTTP synchronously. Required on Blazor WebAssembly which cannot
    /// block the calling thread for sync HTTP — without this, fn:transform from XQuery hits
    /// <see cref="Engine.HttpResourceLoader.GetStringAsync(Uri, CancellationToken)"/> and throws FOXT0001.
    /// </summary>
    /// <remarks>
    /// Mirrors the engine-internal fn:transform path (XsltTransformer.cs:28485-28505) which
    /// consults <see cref="PreloadedResources"/> via <c>_context._options.PreloadedResources</c>.
    /// Set this on the singleton registered as <see cref="PhoenixmlDb.XQuery.Functions.TransformFunction.Provider"/>
    /// before running queries that call fn:transform with a stylesheet-location URI.
    /// Martin Honnen 2026-06-01: DocBook xslTNG fn:transform-from-XQuery failed on WASM.
    /// </remarks>
    public PreloadedResources? PreloadedResources { get; set; }

    /// <inheritdoc/>
    public async ValueTask<object?> TransformAsync(
        IDictionary<object, object?> options,
        PhoenixmlDb.XQuery.Ast.ExecutionContext context)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(context);

        var stylesheetLocation = GetStringOption(options, "stylesheet-location");
        var stylesheetNode = GetOption(options, "stylesheet-node");
        var stylesheetText = GetStringOption(options, "stylesheet-text");
        var deliveryFormat = GetStringOption(options, "delivery-format") ?? "document";
        // initial-template is an xs:QName per spec, exactly like initial-function below.
        // Reading it only as a string kept the local name and silently dropped the namespace.
        // initial-mode is one too: read as a string, a mode in a namespace lost its namespace, and a
        // "Q{uri}local" string (as the XSLT side reads one) named no mode.
        var initialTemplate = GetQNameOption(options, "initial-template");
        var initialMode = GetQNameOption(options, "initial-mode");
        // initial-function is a QName (xs:QName per spec); function-params is an array.
        // Used by Saxon-style fn:transform invocations that target an xsl:function rather
        // than apply-templates / a named template. Without these the provider would fall
        // through to the default apply-templates path with no source — Martin Honnen's
        // report: fn:transform with initial-function returned empty ?output even with
        // delivery-format='raw'.
        var initialFunctionQName = GetOption(options, "initial-function") as QName?;
        var functionParamsRaw = GetOption(options, "function-params");
        var sourceNode = GetOption(options, "source-node");
        // source-location: alternative to source-node carrying a URI string. Per Saxon
        // (https://www.saxonica.com/html/documentation12/functions/fn/transform.html)
        // and the XPath 4.0 draft (qt4cg.org function spec), the principal input is
        // loaded from the URI — enabling streaming when the engine can read the
        // document in document order. We resolve relative URIs against the caller's
        // static base URI just like stylesheet-location does.
        var sourceLocation = GetStringOption(options, "source-location");
        var staticParamsMap = GetOption(options, "static-params") as IDictionary<object, object?>;
        // Read as XsltTransformFunction reads them for stylesheet callers; this side read none of
        // them, so a query's initial-match-selection, post-process and package-name were dropped.
        var initialMatchSelection = GetOption(options, "initial-match-selection");
        var postProcessFn = GetOption(options, "post-process") as PhoenixmlDb.XQuery.Ast.XQueryFunction;
        var packageName = GetStringOption(options, "package-name");
        var packageVersion = GetStringOption(options, "package-version");

        // Unwrap single-item arrays (from map constructor)
        if (sourceNode is object?[] srcArr && srcArr.Length == 1)
            sourceNode = srcArr[0];
        if (stylesheetNode is object?[] ssArr && ssArr.Length == 1)
            stylesheetNode = ssArr[0];

        var nodeStore = context.NodeStore;

        // Determine stylesheet XML
        string stylesheetXml;
        Uri? baseUri = null;
        // The calling query's resource policy governs the whole nested transformation: the
        // stylesheet and source locations, and everything the stylesheet reads.
        var policy = context.ResourcePolicy;

        if (stylesheetLocation != null && policy != null)
        {
            (stylesheetXml, baseUri) = await ReadAuthorizedAsync(stylesheetLocation, context.StaticBaseUri, context.ModuleLocation,
                PhoenixmlDb.XQuery.Security.ResourceAccessKind.ImportStylesheet, policy).ConfigureAwait(false);
        }
        else if (stylesheetLocation != null)
        {
            // Resolve relative URI against static base URI
            var resolvedUri = stylesheetLocation;
            var staticBase = context.StaticBaseUri;
            if (staticBase != null && !Uri.TryCreate(resolvedUri, UriKind.Absolute, out _))
            {
                if (Uri.TryCreate(staticBase, UriKind.Absolute, out var sbu))
                {
                    var resolved = new Uri(sbu, resolvedUri);
                    resolvedUri = resolved.AbsoluteUri;
                    baseUri = resolved;
                }
            }
            else if (Uri.TryCreate(resolvedUri, UriKind.Absolute, out var absUri))
            {
                baseUri = absUri;
            }

            if (baseUri != null && baseUri.IsFile)
                stylesheetXml = await File.ReadAllTextAsync(baseUri.LocalPath).ConfigureAwait(false);
            else if (baseUri != null && (baseUri.Scheme == Uri.UriSchemeHttp || baseUri.Scheme == Uri.UriSchemeHttps))
            {
                // HTTP(S) stylesheet-location: consult preload cache first, then fetch.
                // Mirrors Engine/XsltTransformer.cs:28485-28505 — the XQuery-side mirror
                // previously went straight to HttpResourceLoader and bypassed the cache,
                // so fn:transform-from-XQuery threw FOXT0001 on Blazor WASM even when the
                // host had supplied the stylesheet via PreloadedResources.
                // Martin Honnen 2026-06-01: DocBook xslTNG WASM regression.
                if (PreloadedResources is { } preloaded && preloaded.TryGet(baseUri, out var preloadedContent))
                {
                    stylesheetXml = preloadedContent;
                }
                else if (OperatingSystem.IsBrowser())
                {
                    throw new XQueryException("FOXT0001",
                        $"Cannot fetch stylesheet '{baseUri}' on Blazor WebAssembly: " +
                        "synchronous HTTP I/O is not supported. Pre-fetch the stylesheet " +
                        "asynchronously and pass it through PreloadedResources on " +
                        "XsltTransformProvider (or supply stylesheet-text directly).");
                }
                else
                {
                    stylesheetXml = await PhoenixmlDb.Xslt.Engine.HttpResourceLoader.GetStringAsync(baseUri).ConfigureAwait(false);
                }
            }
            else
            {
                var dir = staticBase != null
                    ? Path.GetDirectoryName(new Uri(staticBase).LocalPath) ?? "."
                    : ".";
                var fullPath = Path.Combine(dir, resolvedUri);
                stylesheetXml = await File.ReadAllTextAsync(fullPath).ConfigureAwait(false);
                baseUri = new Uri(fullPath);
            }
        }
        else if (stylesheetNode is XdmNode ssNode)
        {
            stylesheetXml = SerializeNode(ssNode, nodeStore);
            if (string.IsNullOrWhiteSpace(stylesheetXml))
                throw new XQueryException("FOXT0001", "Stylesheet node has no content");
        }
        else if (stylesheetText != null)
        {
            stylesheetXml = stylesheetText;
        }
        else if (packageName != null)
        {
            // The package is found in the catalog the caller's vendor options name (a query has no
            // stylesheet catalog of its own), as XsltTransformFunction finds one in its stylesheet's.
            // Under a resource policy no such catalog is honoured.
            Uri? catalogBase = context.StaticBaseUri is { } sb && Uri.TryCreate(sb, UriKind.Absolute, out var sbu) ? sbu : null;
            var catalog = policy is null
                ? VendorOptionPackages.BuildCatalog(options, node => SerializeNode(node, nodeStore), catalogBase)
                : null;
            if (catalog == null || !catalog.TryGetValue(packageName, out var entries))
                throw new XQueryException("FOXT0001", $"Package '{packageName}' not found");
            var matchedFile = Engine.StylesheetParser.SelectMatchingPackage(entries, packageVersion, PackageVersionResolution.Highest)
                ?? throw new XQueryException("FOXT0001", $"No matching version for package '{packageName}' (requested '{packageVersion}')");
            // The location is a URI (a vendor-options entry gives file:///...); a relative one resolves against
            // the catalog's base, not the process folder. Only a file: URI is read here: any other scheme would
            // turn into a local path of the same name (new Uri("http://h/a.xsl").LocalPath is "/a.xsl").
            var location = Uri.TryCreate(matchedFile, UriKind.Absolute, out var absolute) ? absolute
                : catalogBase is not null && Uri.TryCreate(catalogBase, matchedFile, out var resolved) ? resolved
                : null;
            if (location is null || !string.Equals(location.Scheme, Uri.UriSchemeFile, StringComparison.Ordinal))
                throw new XQueryException("FOXT0001", $"Package '{packageName}' has a location that is not a file: '{matchedFile}'");
            stylesheetXml = await File.ReadAllTextAsync(location.LocalPath).ConfigureAwait(false);
            baseUri = location;
        }
        else
        {
            throw new XQueryException("FOXT0001",
                "No stylesheet specified (stylesheet-location, stylesheet-node, stylesheet-text, or package-name required)");
        }

        // Build static params dictionary
        Dictionary<string, string>? staticParams = null;
        if (staticParamsMap != null)
        {
            staticParams = new Dictionary<string, string>();
            foreach (var (key, value) in staticParamsMap)
            {
                var paramName = key is QName qn
                    ? (qn.Namespace != NamespaceId.None && !string.IsNullOrEmpty(qn.ExpandedNamespace)
                        ? $"Q{{{qn.ExpandedNamespace}}}{qn.LocalName}"
                        : qn.LocalName)
                    : key.ToString() ?? "";
                staticParams[paramName] = StringValueOf(value);
            }
        }

        // Create transformer and load stylesheet
        // The transformation is part of the calling query: it stops at the query's regex match
        // timeout and on its cancellation. Built with the policy alone, it had neither, so
        // fn:transform was a way for a query to run outside QueryExecutionLimits.
        var callingQuery = context as PhoenixmlDb.XQuery.Execution.QueryExecutionContext;
        var queryToken = callingQuery?.CancellationToken ?? default;
        var transformer = new XsltTransformer
        {
            ResourcePolicy = policy,
            RegexMatchTimeout = callingQuery?.Limits.RegexMatchTimeout,
            MaxStringLength = callingQuery?.Limits.MaxStringLength,
        };
        // Under a policy, a package catalog named by the caller's vendor options is not honoured:
        // it would choose files to load outside the policy.
        var packageCatalog = policy is null
            ? VendorOptionPackages.BuildCatalog(options, node => SerializeNode(node, nodeStore), baseUri)
            : null;
        await transformer.LoadStylesheetAsync(stylesheetXml, baseUri, staticParams, packageCatalog).ConfigureAwait(false);

        // Set initial template / mode / function
        if (initialTemplate is { } tmpl)
            transformer.SetInitialTemplate(tmpl.LocalName, tmpl.NamespaceUri);
        if (initialMode is { } mode)
            transformer.SetInitialMode(mode.LocalName, mode.NamespaceUri);
        // global-context-item (item()), read as the XSLT side reads it (a one-item array is its item). It
        // was not read here, so "." in a global variable was XPDY0002. A node of the caller's store is
        // read as the run's own copy (EntryNodeImport).
        if (GetOption(options, "global-context-item") is { } globalContextItem)
            transformer.SetGlobalContextItem(globalContextItem is object?[] { Length: 1 } one ? one[0] : globalContextItem);
        // initial-match-selection: the items templates are applied to (apply-templates invocation,
        // F&O 3.1 §16.3.2). With an initial-template it is not part of the invocation and is ignored;
        // a source (source-node / source-location) is the match selection itself.
        if (initialMatchSelection != null && sourceNode is null && sourceLocation is null && initialTemplate is null)
            transformer.SetInitialModeSelectValue(initialMatchSelection);
        // source-node with no initial template (apply-templates invocation, F&O 3.1 fn:transform): the
        // node itself is the initial match selection and the root of its tree the global context item
        // when none is given. It is not serialized and parsed again: the run reads its copy of the tree,
        // and a node of that copy it returns is the caller's own node (EntryNodeImport). A parsed copy
        // started at a new root, gave the node no ancestors or siblings, and returned copies.
        XdmNode? startNode = null;
        if (initialTemplate is null && sourceNode is XdmNode given)
            startNode = given;
        if (startNode != null)
        {
            transformer.SetInitialModeSelectValue(startNode);
            if (GetOption(options, "global-context-item") is null)
                transformer.SetGlobalContextItem(Engine.OwnerReader.RootOf(startNode,
                    callingQuery is { } query
                        ? Engine.StorelessPolicy.QueryProvider(query)
                        : Engine.StorelessPolicy.HostResolver(null)));
        }
        if (initialFunctionQName is { } funcQName)
        {
            // fn:QName(uri, qname) populates RuntimeNamespace, not ExpandedNamespace
            // (the latter is reserved for parser-time EQName Q{uri}local syntax).
            // ResolvedNamespace returns whichever is set — required so
            // QName('http://example.com/mf','foo') from XQuery resolves correctly
            // when used as fn:transform's initial-function key. Without this fall-through,
            // the namespace gets dropped and the function lookup hits XTDE0041 even
            // though the function is registered under the right namespace.
            var nsUri = !string.IsNullOrEmpty(funcQName.ResolvedNamespace)
                ? funcQName.ResolvedNamespace
                : null;
            transformer.SetInitialFunction(funcQName.LocalName, nsUri);
            // function-params is an XDM array — represented as List<object?> in our XDM
            // surface but coming through the map constructor it can also arrive as
            // object?[]. Walk it positionally and feed each element to the engine.
            if (functionParamsRaw is System.Collections.IList list)
            {
                foreach (var item in list)
                {
                    // Node arguments live in the XQuery-side store; their child/attribute
                    // NodeIds don't resolve in the inner XSLT engine's store. Mirror the
                    // in-engine path (XsltTransformer line ~27690): serialize to XML and
                    // wrap as CrossStoreNodeRef so the inner engine re-parses into its
                    // own store. Without this, xsl:evaluate against a passed-in node
                    // appears typed correctly but child/* navigation returns empty
                    // (Martin's Schematron repro after the namespace-id fix).
                    if (item is Xdm.Nodes.XdmElement or Xdm.Nodes.XdmDocument)
                    {
                        var xml = SerializeNode((Xdm.Nodes.XdmNode)item, nodeStore);
                        transformer.AddInitialFunctionArgument(
                            new Engine.XsltTransformEngine.CrossStoreNodeRef(
                                xml,
                                IsElement: item is Xdm.Nodes.XdmElement));
                    }
                    else
                    {
                        transformer.AddInitialFunctionArgument(item);
                    }
                }
            }
        }

        // Set static-params as runtime parameters too
        if (staticParamsMap != null)
        {
            foreach (var (key, value) in staticParamsMap)
            {
                var paramName = key is QName qn ? qn.LocalName : key.ToString() ?? "";
                transformer.SetParameter(paramName, StringValueOf(value));
            }
        }

        // The three parameter-bearing options of fn:transform, read through the SAME helper the
        // XSLT-side implementation uses. Note these keep their XDM values: only static-params
        // above are string-valued, because those are consumed at compile time.
        if (TransformParameterOptions.Read(options, "stylesheet-params") is { } styleParams)
        {
            foreach (var (name, value) in styleParams)
                transformer.SetParameter(name, value);
        }
        if (TransformParameterOptions.Read(options, "template-params") is { } tmplParams)
        {
            foreach (var (name, value) in tmplParams)
                transformer.SetInitialTemplateParameter(name, value);
        }
        if (TransformParameterOptions.Read(options, "tunnel-params") is { } tunnelParams)
        {
            foreach (var (name, value) in tunnelParams)
                transformer.SetInitialTunnelParameter(name, value);
        }

        // Resolve the principal input.
        // Precedence: source-node beats source-location when both are supplied (Saxon
        // behaviour — the spec is silent on this). source-location fetches the URI
        // and feeds the XML to the transformer; relative URIs resolve against the
        // caller's static base URI (mirrors the stylesheet-location branch above).
        string? inputXml = null;
        // Hoisted so the result-base computation below can use the resolved source URI as the
        // result tree's base when the principal input came from source-location.
        Uri? resolvedSourceUri = null;
        if (startNode is null && sourceNode is XdmNode srcNode)
        {
            inputXml = SerializeNode(srcNode, nodeStore);
        }
        else if (sourceLocation != null && policy != null)
        {
            (inputXml, resolvedSourceUri) = await ReadAuthorizedAsync(sourceLocation, context.StaticBaseUri, context.ModuleLocation,
                PhoenixmlDb.XQuery.Security.ResourceAccessKind.ReadDocument, policy).ConfigureAwait(false);
        }
        else if (sourceLocation != null)
        {
            var staticBase = context.StaticBaseUri;
            Uri? resolved = null;
            if (Uri.TryCreate(sourceLocation, UriKind.Absolute, out var absSrc))
            {
                resolved = absSrc;
            }
            else if (staticBase != null && Uri.TryCreate(staticBase, UriKind.Absolute, out var sb))
            {
                resolved = new Uri(sb, sourceLocation);
            }
            resolvedSourceUri = resolved;

            if (resolved == null)
            {
                // Plain relative path with no static base — read as file path.
                inputXml = await File.ReadAllTextAsync(Path.GetFullPath(sourceLocation)).ConfigureAwait(false);
            }
            else if (resolved.IsFile)
            {
                inputXml = await File.ReadAllTextAsync(resolved.LocalPath).ConfigureAwait(false);
            }
            else if (resolved.Scheme == Uri.UriSchemeHttp || resolved.Scheme == Uri.UriSchemeHttps)
            {
                // Preload cache first, then fetch — the same order the stylesheet-location branch
                // above uses. This branch went straight to the fetch, so on Blazor WebAssembly an
                // HTTP source-location was unusable even when the host HAD preloaded the document:
                // the identical gap that the stylesheet-location branch was fixed for (Martin
                // Honnen, DocBook xslTNG WASM), left open one option over.
                if (PreloadedResources is { } preloadedSource && preloadedSource.TryGet(resolved, out var cachedSource))
                {
                    inputXml = cachedSource;
                }
                else if (OperatingSystem.IsBrowser())
                {
                    throw new XQueryException("FOXT0001",
                        $"Cannot fetch source-location '{resolved}' on Blazor WebAssembly: " +
                        "synchronous HTTP I/O is not supported. Pre-fetch the document and pass it " +
                        "through PreloadedResources, or supply it as source-node.");
                }
                else
                {
                    inputXml = await Engine.HttpResourceLoader.GetStringAsync(resolved).ConfigureAwait(false);
                }
            }
            else
            {
                throw new XQueryException("FOXT0001",
                    $"source-location: unsupported URI scheme '{resolved.Scheme}'");
            }
        }

        // Determine the base URI to stamp on result document nodes (delivery-format='document').
        // Per XSLT 3.0 a result tree's document node carries a non-null static base URI; without
        // this the parsed result tree had base-uri(.)='' and DocBook's m:docbook pass (which runs
        // over the fn:transform result) hit FORG0002 in a downstream fn:resolve-uri.
        // Precedence: base-output-uri option → source document's base → caller's static base.
        string? resultBaseUri = GetStringOption(options, "base-output-uri");
        if (resultBaseUri == null)
        {
            if (sourceNode is XdmNode srcBaseNode)
                resultBaseUri = PhoenixmlDb.XQuery.Functions.BaseUriFunction.ComputeBaseUri(srcBaseNode, nodeStore);
            else if (sourceLocation != null && resolvedSourceUri != null)
                resultBaseUri = resolvedSourceUri.AbsoluteUri;
        }
        resultBaseUri ??= context.StaticBaseUri;

        // Build result map (XPath 4.0 ordered: "output" then secondary result docs in order)
        var resultMap = new PhoenixmlDb.XQuery.Execution.OrderedXdmMap(EqualityComparer<object>.Default);

        if (string.Equals(deliveryFormat, "raw", StringComparison.Ordinal))
        {
            // delivery-format='raw' returns the typed XDM value of the transformation
            // — preserves booleans/maps/nodes end-to-end instead of XML-roundtripping.
            // Honored when the transformation has a single well-defined return value
            // (initial-function path); template-based invocations still return a doc.
            // Found in Martin Honnen's fn:transform with initial-function returning
            // xs:boolean from xsl:evaluate, where ?output came back empty under both
            // 'document' and 'serialized' because the boolean's serialization
            // ("true"/"false") didn't reparse to a useful XDM document.
            // With source-node as the start node, the engine's raw route, as the stylesheet side runs it:
            // the value route returns typed items only for the JSON and adaptive output methods, so a
            // node of the caller's tree that the stylesheet returned came back as markup, parsed again.
            var rawValue = startNode != null
                ? await transformer.TransformRawValueAsync(inputXml, queryToken).ConfigureAwait(false)
                : await transformer.TransformToValueOrMarkupAsync(inputXml, queryToken).ConfigureAwait(false);
            // The engine wraps any XdmNode/XdmDocument items in raw-delivery results as
            // CrossStoreNodeRef so we can re-anchor them in the XQuery store here —
            // inner-store NodeIds don't resolve outside (Martin Honnen: subtrees came
            // back as <root/> instead of <root>text</root>, path() walked stale Parent
            // chains, and multi-hop env:evaluate lost child navigation entirely).
            var reanchored = ReanchorCrossStoreResult(rawValue, nodeStore as INodeBuilder);
            // The facade hands back serialized markup when the inner template constructed its
            // result rather than returning a typed value. Under raw delivery that markup IS
            // the caller's result, so passing the string through would make ?output a string
            // and any copy-of emit escaped markup. Parse it back into the CALLER's store,
            // unwrapped — raw delivers the nodes themselves, not a document node wrapping
            // them; that is what delivery-format='document' is for. Text carrying no markup
            // stays a string: there is no node to recover and the string is the result.
            // Engine/XsltTransformFunction has done this on the stylesheet side all along.
            // Only the serialized result tree is parsed. A typed xs:string is the result as it
            // stands, markup characters and all.
            if (reanchored is Engine.XsltTransformEngine.SerializedMarkup markup)
                reanchored = markup.Text.Contains('<', StringComparison.Ordinal)
                    ? await ParseRawResultToXdmAsync(markup.Text, nodeStore, policy, context.ModuleLocation, queryToken).ConfigureAwait(false) ?? markup.Text
                    : markup.Text;
            resultMap["output"] = reanchored;
        }
        else
        {
            // 'document' (default) or 'serialized' — go through the engine's serializer.
            var result = await transformer.TransformAsync(inputXml, queryToken).ConfigureAwait(false);
            if (string.Equals(deliveryFormat, "serialized", StringComparison.Ordinal))
            {
                resultMap["output"] = result;
            }
            else
            {
                // 'document' default — parse result XML back to XDM document
                resultMap["output"] = !string.IsNullOrEmpty(result)
                    ? await ParseResultToXdmAsync(result, nodeStore, resultBaseUri, policy, context.ModuleLocation, queryToken).ConfigureAwait(false)
                    : null;
            }
        }

        // Secondary result documents
        foreach (var (href, content) in transformer.SecondaryResultDocuments)
        {
            if (string.Equals(deliveryFormat, "serialized", StringComparison.Ordinal))
                resultMap[href] = content;
            else
            {
                // A secondary result document's base URI is its own (absolute) href, resolved
                // against the result base when relative.
                string? secondaryBase = href;
                if (!Uri.TryCreate(href, UriKind.Absolute, out _)
                    && resultBaseUri != null
                    && Uri.TryCreate(resultBaseUri, UriKind.Absolute, out var rbu)
                    && Uri.TryCreate(rbu, href, out var resolvedHref))
                {
                    secondaryBase = resolvedHref.AbsoluteUri;
                }
                resultMap[href] = await ParseResultToXdmAsync(content, nodeStore, secondaryBase, policy, context.ModuleLocation, queryToken).ConfigureAwait(false);
            }
        }

        // post-process: applied to each result, principal and secondary, in the form it is delivered
        // in; its value takes the result's place (F&O 3.1 §16.3.2), as XsltTransformFunction does.
        if (postProcessFn != null)
        {
            foreach (var key in new List<object>(resultMap.Keys))
            {
                var uri = key as string ?? key.ToString() ?? "";
                resultMap[key] = await postProcessFn.InvokeAsync([uri, resultMap[key]], context).ConfigureAwait(false);
            }
        }

        return resultMap;
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

    private static string? GetStringOption(IDictionary<object, object?> options, string key)
    {
        if (options.TryGetValue(key, out var val) && val != null)
            return StringValueOf(val);
        return null;
    }


    private static object? GetOption(IDictionary<object, object?> options, string key)
    {
        options.TryGetValue(key, out var val);
        return val;
    }

    /// <summary>
    /// An xs:QName option (initial-template, initial-mode) as a local name and a namespace URI (null for
    /// none), read as the XSLT side reads it: an xs:QName, a "Q{uri}local" string, or a plain name. An
    /// xs:QName made by fn:QName(uri, local) has its namespace in RuntimeNamespace, so ResolvedNamespace
    /// is the one to read: dropping it looked up {}main for a template declared name="app:main".
    /// </summary>
    private static (string LocalName, string? NamespaceUri)? GetQNameOption(IDictionary<object, object?> options, string key)
    {
        if (!options.TryGetValue(key, out var val) || val is null)
            return null;
        if (val is QName qn)
            return (qn.LocalName, string.IsNullOrEmpty(qn.ResolvedNamespace) ? null : qn.ResolvedNamespace);
        var text = StringValueOf(val);
        if (text.StartsWith("Q{", StringComparison.Ordinal) && text.IndexOf('}', 2) is var close and > 0)
        {
            var uri = text[2..close];
            return (text[(close + 1)..], uri.Length == 0 ? null : uri);
        }
        return (text, null);
    }

    /// <summary>
    /// Walks the raw result from <c>TransformToValueAsync</c>, re-parsing any
    /// <see cref="Engine.XsltTransformEngine.CrossStoreNodeRef"/> wrappers into the
    /// caller's <paramref name="outerBuilder"/> so the returned nodes carry NodeIds
    /// that the XQuery side can navigate. Without this, raw-delivery node results
    /// reach XQuery anchored to the (now-dying) inner XSLT engine's store; outer-side
    /// child navigation, <c>path()</c>, and serialization all return wrong/empty values.
    /// </summary>
    /// <summary>
    /// Re-parses any <c>CrossStoreNodeRef</c> in a raw fn:transform result back into a node in
    /// the CALLER's store. Internal, not private, because BOTH fn:transform implementations need
    /// it — this provider for XQuery callers and XsltTransformFunction for XSLT ones. It was
    /// private and only the XQuery side called it, so a stylesheet calling fn:transform with
    /// delivery-format='raw' got the raw wrapper back as an atomic value:
    ///
    ///   $x:result  ->  CrossStoreNodeRef { Xml = &lt;context-child/&gt;, IsElement = True }
    ///
    /// which is not a node, so `instance of element(context-child)` was false and every test
    /// that navigated the result saw nothing.
    /// </summary>
    internal static object? ReanchorCrossStoreResult(object? value, INodeBuilder? outerBuilder)
    {
        if (value is null) return value;
        // A caller with no store to build in gets the nodes in a store of their own: never the
        // wrapper, which is not a node.
        outerBuilder ??= new XQuery.XdmDocumentStore();
        // One parsed tree per DISTINCT root, shared across the whole result. Parsing per item
        // would put two <book> siblings into two separate copies of their document, so
        // $r[1]/.. is $r[2]/.. would be false and each would report itself as the only child.
        // A root is the inner node itself where the wrapper has it: two trees that serialize
        // alike are still two trees.
        var trees = new Dictionary<object, NodeId?>(RootKeyComparer.Instance);
        return Reanchor(value, outerBuilder, trees);
    }

    private static object? Reanchor(object? value, INodeBuilder builder, Dictionary<object, NodeId?> trees)
    {
        switch (value)
        {
            case Engine.XsltTransformEngine.CrossStoreNodeRef wrapped:
                return ReanchorOne(wrapped, builder, trees);
            case object?[] arr:
            {
                var result = new object?[arr.Length];
                for (var i = 0; i < arr.Length; i++)
                    result[i] = Reanchor(arr[i], builder, trees);
                return result;
            }
            default:
                return value;
        }
    }

    /// <summary>Inner root nodes by reference; serialized roots (no inner node known) by their text.</summary>
    private sealed class RootKeyComparer : IEqualityComparer<object>
    {
        internal static readonly RootKeyComparer Instance = new();

        public new bool Equals(object? x, object? y)
            => x is string a && y is string b ? string.Equals(a, b, StringComparison.Ordinal) : ReferenceEquals(x, y);

        public int GetHashCode(object obj)
            => obj is string s ? StringComparer.Ordinal.GetHashCode(s) : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(obj);
    }

    private static object? ReanchorOne(
        Engine.XsltTransformEngine.CrossStoreNodeRef wrapped, INodeBuilder builder,
        Dictionary<object, NodeId?> trees)
    {
        // One owner = keep: a node the caller's store already holds (a run in the caller's own store)
        // comes back as itself, with its identity. The node's id is the inner run's: in a store of
        // its own it can fall in the run of a freed temporary tree of the caller's, which a lookup
        // by id reports as an error (xslt#516), so the transform's store is asked about the object.
        if (wrapped.Node is { } own && (ReferenceEquals(own.Store, builder)
            || (builder is XdmInMemoryStore memory ? memory.HoldsLive(own) : ReferenceEquals(builder.GetNode(own.Id), own))))
            return own;
        if (string.IsNullOrEmpty(wrapped.Xml)) return null;
        var store = builder as INodeStore;
        try
        {
            // Wrapped.Xml is the serialized ROOT of the node's tree, not the node — so the
            // ancestors survive the crossing. Parse it once per distinct root.
            var key = wrapped.Root ?? wrapped.Xml;
            if (!trees.TryGetValue(key, out var docId))
            {
                var doc = new System.Xml.XmlDocument { PreserveWhitespace = true };
                doc.LoadXml(wrapped.Xml);
                var parsed = PhoenixmlDb.XQuery.Functions.ParseXmlFunction.ConvertToXdm(doc, builder);
                docId = parsed.Id;
                trees[key] = docId;
            }
            if (docId is not { } rootDocId || store?.GetNode(rootDocId) is not XdmDocument localDoc)
                return null;

            // A root that was an element has no document node over it: its path starts at that
            // element, not at the document node the parse put over it.
            object? current = localDoc;
            if (wrapped.RootIsElement)
            {
                if (localDoc.DocumentElement is not { } rootId || store.GetNode(rootId) is not XdmElement rootElement)
                    return null;
                current = rootElement;
            }

            // No path means the node WAS the root — the pre-existing case.
            if (wrapped.ChildPath is not { Length: > 0 } path)
            {
                if (!wrapped.RootIsElement && wrapped.IsElement && localDoc.DocumentElement is { } rid
                    && store.GetNode(rid) is XdmElement rootElem)
                    current = rootElem;
                return current;
            }

            // Walk the recorded child indices down from the root.
            foreach (var idx in path)
            {
                var kids = current switch
                {
                    XdmDocument d => d.Children,
                    XdmElement e => e.Children,
                    _ => null,
                };
                if (kids is null || idx < 0 || idx >= kids.Count) return null;
                current = store.GetNode(kids[idx]);
                if (current is null) return null;
            }
            return current;
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    private static string StringValueOf(object? value)
    {
        return value switch
        {
            null => "",
            string s => s,
            bool b => b ? "true" : "false",
            XdmNode node => node.StringValue,
            _ => value.ToString() ?? ""
        };
    }

    /// <summary>
    /// Serializes an XDM node to XML markup using the node store from the execution context.
    /// </summary>
    private static string SerializeNode(XdmNode node, INodeStore? nodeStore)
    {
        var sb = new StringBuilder();
        SerializeNodeToXml(node, nodeStore, sb);
        return sb.ToString();
    }

    private static void SerializeNodeToXml(XdmNode node, INodeStore? store, StringBuilder sb)
    {
        switch (node)
        {
            case XdmDocument doc:
                foreach (var childId in doc.Children)
                    if (store?.GetNode(childId) is XdmNode child)
                        SerializeNodeToXml(child, store, sb);
                break;

            case XdmElement elem:
                var prefix = elem.Prefix;
                var localName = elem.LocalName;
                var qname = !string.IsNullOrEmpty(prefix) ? $"{prefix}:{localName}" : localName;
                sb.Append('<').Append(qname);

                // Namespace declarations
                foreach (var nsDecl in elem.NamespaceDeclarations)
                {
                    var nsUri = store?.GetNamespaceUri(nsDecl.Namespace) ?? "";
                    if (string.IsNullOrEmpty(nsDecl.Prefix))
                        sb.Append(" xmlns=\"").Append(nsUri).Append('"');
                    else
                        sb.Append(" xmlns:").Append(nsDecl.Prefix).Append("=\"").Append(nsUri).Append('"');
                }

                // Attributes
                foreach (var attrId in elem.Attributes)
                    if (store?.GetNode(attrId) is XdmAttribute attr)
                    {
                        var attrName = !string.IsNullOrEmpty(attr.Prefix)
                            ? $"{attr.Prefix}:{attr.LocalName}"
                            : attr.LocalName;
                        sb.Append(' ').Append(attrName).Append("=\"").Append(EscapeAttr(attr.Value)).Append('"');
                    }

                // Children
                var hasChildren = false;
                foreach (var childId in elem.Children)
                {
                    if (!hasChildren) { sb.Append('>'); hasChildren = true; }
                    if (store?.GetNode(childId) is XdmNode child)
                        SerializeNodeToXml(child, store, sb);
                }

                if (hasChildren)
                    sb.Append("</").Append(qname).Append('>');
                else
                    sb.Append("/>");
                break;

            case XdmText text:
                sb.Append(EscapeText(text.Value));
                break;

            case XdmComment comment:
                sb.Append("<!--").Append(comment.Value).Append("-->");
                break;

            case XdmProcessingInstruction pi:
                sb.Append("<?").Append(pi.Target);
                if (!string.IsNullOrEmpty(pi.Value))
                    sb.Append(' ').Append(pi.Value);
                sb.Append("?>");
                break;
        }
    }

    private static string EscapeAttr(string value)
        => CharacterEscaper.EscapeXmlAttribute(value);

    private static string EscapeText(string value)
        => CharacterEscaper.EscapeXmlText(value);

    /// <summary>
    /// Parses a result XML string back to an XDM document node using the context's node store,
    /// or returns the string if the node store doesn't support building or the XML is malformed.
    /// </summary>
    /// <summary>
    /// Parses a raw-delivery result into the caller's store and UNWRAPS it: raw delivery hands
    /// back the nodes the transform produced, not a document node around them.
    /// </summary>
    /// <returns>The single node, an <c>object?[]</c> of nodes, or null when the text will not parse.</returns>
    /// <summary>
    /// Reads <paramref name="location"/> under <paramref name="policy"/>: resolved against the
    /// caller's static base, authorised for <paramref name="access"/>, and read from the
    /// authorised URI (HTTP redirects re-authorised). FOXT0001 if refused.
    /// </summary>
    private async ValueTask<(string Xml, Uri Uri)> ReadAuthorizedAsync(string location, string? staticBase, string? moduleLocation,
        PhoenixmlDb.XQuery.Security.ResourceAccessKind access, PhoenixmlDb.XQuery.Security.ResourcePolicy policy)
    {
        var baseUri = staticBase != null && Uri.TryCreate(staticBase, UriKind.Absolute, out var b) ? b : null;
        // The host's own content first; with it nothing is opened here by name.
        try
        {
            var caller = new PhoenixmlDb.XQuery.Security.ResourceCaller(baseUri,
                PhoenixmlDb.XQuery.Security.ResourceGate.Caller(staticBase, moduleLocation).ModuleUri);
            if (PhoenixmlDb.XQuery.Security.ResourceGate.HostContent(policy, location, caller, access) is { } supplied)
                return (supplied.ReadText(), supplied.BaseUri);
        }
        catch (PhoenixmlDb.XQuery.Security.ResourceAccessDeniedException e)
        {
            throw new XQueryException("FOXT0001", e.Message);
        }
        Uri authorized;
        try
        {
            authorized = policy.Authorize(location, access, baseUri);
        }
        catch (PhoenixmlDb.XQuery.Security.ResourceAccessDeniedException e)
        {
            throw new XQueryException("FOXT0001", e.Message);
        }
        if (authorized.IsFile)
        {
            // Opened, then judged by the file actually open: a link put on the path since the
            // check is not followed out of the allowed roots.
            try
            {
                return (await PhoenixmlDb.XQuery.Security.AuthorizedFile.ReadAllTextAsync(policy, authorized, access, location)
                    .ConfigureAwait(false), authorized);
            }
            catch (PhoenixmlDb.XQuery.Security.ResourceAccessDeniedException e)
            {
                throw new XQueryException("FOXT0001", e.Message);
            }
        }
        if (authorized.Scheme == Uri.UriSchemeHttp || authorized.Scheme == Uri.UriSchemeHttps)
        {
            if (PreloadedResources is { } preloaded && preloaded.TryGet(authorized, out var cached))
                return (cached, authorized);
            if (OperatingSystem.IsBrowser())
                throw new XQueryException("FOXT0001", $"Cannot fetch '{authorized}' on Blazor WebAssembly: pre-fetch it through PreloadedResources.");
            var text = access == PhoenixmlDb.XQuery.Security.ResourceAccessKind.ImportStylesheet
                ? await Engine.HttpResourceLoader.GetStringAsync(authorized, policy).ConfigureAwait(false)
                : await Engine.HttpDocumentLoader.GetStringAsync(authorized, policy).ConfigureAwait(false);
            return (text, authorized);
        }
        throw new XQueryException("FOXT0001", $"Cannot read '{location}': unsupported URI scheme '{authorized.Scheme}'");
    }

    private static async ValueTask<object?> ParseRawResultToXdmAsync(string xml, INodeStore? nodeStore,
        PhoenixmlDb.XQuery.Security.ResourcePolicy? policy, string? moduleLocation, CancellationToken cancellationToken)
    {
        // A serialized result document opens with an XML declaration. It is legal there and
        // illegal inside the wrapper this parse needs, so it has to come off first — the same
        // trap that made the stylesheet-side parse fail and return markup as a string.
        var declarationEnd = xml.StartsWith("<?xml", StringComparison.Ordinal)
            ? xml.IndexOf("?>", StringComparison.Ordinal)
            : -1;
        if (declarationEnd >= 0)
            xml = xml[(declarationEnd + 2)..].TrimStart();

        var parsed = await ParseResultToXdmAsync($"<_wrap_>{xml}</_wrap_>", nodeStore, null, policy, moduleLocation, cancellationToken).ConfigureAwait(false);
        if (parsed is not XdmDocument wrapperDoc
            || !wrapperDoc.DocumentElement.HasValue
            || nodeStore is null)
            return null;

        if (nodeStore.GetNode(wrapperDoc.DocumentElement.Value) is not XdmElement wrapper)
            return null;

        // Children travel as NodeIds and are resolved through the store — the navigation idiom
        // this file already uses; INodeStore exposes no GetChildren.
        var children = new List<object?>(wrapper.Children.Count);
        foreach (var childId in wrapper.Children)
        {
            if (nodeStore.GetNode(childId) is not { } child)
                continue;
            // Detach from the throwaway wrapper so the caller sees parentless nodes, exactly as a
            // raw result produced in its own store would be.
            child.Parent = null;
            children.Add(child);
        }
        // The wrapper leaves the store, in a store that can change it, so that no node of the store lists
        // them: an update finds the parent of a target whose Parent is not set in its store's child lists,
        // and found the wrapper (an insert before a raw result went into it instead of raising XUDY0029).
        // The wrapper as a whole, not each child: one removal, whatever the size of the result. Its
        // document no longer lists it. Nothing reads the wrapper or its document after this method.
        if (nodeStore is PhoenixmlDb.XQuery.Execution.IUpdatableNodeStore updatable)
        {
            updatable.RemoveChild(wrapperDoc.Id, wrapper.Id);
            updatable.RemoveNode(wrapper.Id);
        }

        return children.Count switch
        {
            0 => null,
            1 => children[0],
            _ => children.ToArray(),
        };
    }

    private static ValueTask<object?> ParseResultToXdmAsync(string xml, INodeStore? nodeStore, string? resultBaseUri,
        PhoenixmlDb.XQuery.Security.ResourcePolicy? policy, string? moduleLocation, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(xml))
            return ValueTask.FromResult<object?>(null);

        if (nodeStore is INodeBuilder builder)
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                return ValueTask.FromResult<object?>(ParseResultDocument(xml, builder, resultBaseUri, policy, moduleLocation, cancellationToken));
            }
            catch (PhoenixmlDb.XQuery.Functions.XQueryException ex) when (ex.ErrorCode == "FODC0006")
            {
                // The legacy first pass used XmlDocument.LoadXml to distinguish an ordinary
                // serialization string from XML that XmlReader's stricter fn:parse-xml validation
                // refuses (for example an invalid character reference or a blocked external DTD).
                // Run that compatibility probe only on failure; normal document results now parse once.
                var probe = new XmlDocument { PreserveWhitespace = true };
                try
                {
                    probe.LoadXml(xml);
                    throw;
                }
            catch (XmlException)
            {
                return ValueTask.FromResult<object?>(xml);
            }
        }
        }

        // No node builder — return serialized string
        return ValueTask.FromResult<object?>(xml);
    }

    /// <summary>
    /// The second parse of a result: what fn:parse-xml does with no base URI, under the calling
    /// query's resource policy (with none, nothing outside the result text is read): the same reader
    /// and the same FODC0006 for a text it refuses, with the calling query's cancellation passed to
    /// the conversion.
    /// </summary>
    private static XdmDocument ParseResultDocument(string xml, INodeBuilder builder, string? resultBaseUri,
        PhoenixmlDb.XQuery.Security.ResourcePolicy? policy, string? moduleLocation, CancellationToken cancellationToken)
    {
        XdmDocument xdmDoc;
        try
        {
            // The calling query's policy governs this parse as it governs fn:parse-xml. With no policy,
            // nothing outside the result text is read.
            var doc = ParseXmlFunction.LoadXmlWithDtd(xml, baseUri: null,
                policy: policy ?? PhoenixmlDb.XQuery.Security.ResourcePolicy.InMemoryOnly, moduleLocation: moduleLocation);
            xdmDoc = ParseXmlFunction.ConvertToXdm(doc, builder, documentUri: null, cancellationToken);
        }
        catch (XmlException ex)
        {
            throw new PhoenixmlDb.XQuery.Functions.XQueryException("FODC0006", $"Error parsing XML: {ex.Message}");
        }
        // Temp/result trees have no document URI, but per XSLT 3.0 the document
        // node of a result tree carries the static base URI of the constructing
        // instruction (never null). DocBook's fp:run-transforms calls fn:transform
        // and runs its m:docbook pass over this tree; a null base produced
        // base-uri(.)='' → FORG0002 in fn:resolve-uri downstream.
        xdmDoc.DocumentUri = null;
        xdmDoc.BaseUri = resultBaseUri;
        return xdmDoc;
    }
}
