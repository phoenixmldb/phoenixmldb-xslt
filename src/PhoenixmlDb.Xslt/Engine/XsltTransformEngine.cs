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
/// XSLT transformation engine.
/// </summary>
public sealed partial class XsltTransformEngine
{
    private readonly XsltStylesheet _stylesheet;
    private readonly TemplateIndex _templateIndex;
    private readonly PhoenixmlDb.XQuery.ISchemaProvider? _schemaProvider;

    // Character maps loaded at runtime from an xsl:result-document/@parameter-document (XSLT 3.0
    // §27.1). The parameter-document URI is an AVT resolved at runtime, so its inline character maps
    // cannot be registered in the compiled stylesheet's map table; they are registered here under a
    // synthetic GUID QName and merged in by FinalizeOutput. Cleared at the start of every transform,
    // so it only ever holds the current transform's maps (no cross-transform accumulation).
    private readonly Dictionary<QName, XsltCharacterMap> _runtimeCharacterMaps = new();

    /// <summary>
    /// Registers a character map loaded at runtime (from an xsl:result-document parameter-document)
    /// under a fresh synthetic QName and returns that name, for inclusion in a use-character-maps list.
    /// </summary>
    internal QName RegisterRuntimeCharacterMap(Dictionary<int, string> mappings)
    {
        var name = new QName(NamespaceId.None, "rd-param-doc-character-map" + Guid.NewGuid().ToString("N"));
        _runtimeCharacterMaps[name] = new XsltCharacterMap { Name = name, Mappings = mappings };
        return name;
    }

    // Temp-tree base-URI preservation sentinel. Emitted by the temp-tree serializer only
    // (gated by _tempTreeSerializeDepth) and always stripped by the reparse, so it never
    // appears in any user-visible output. See TryEmitBaseSentinel / ReadXdmElementFromReader
    // / ConvertXmlNode for the round-trip.
    internal const string BaseSentinelNs = "http://phoenixmldb/internal/base-uri";
    internal const string BaseSentinelPrefix = "_pxbase_";
    internal const string BaseSentinelLocalName = "base";

    /// <summary>
    /// Secondary result documents from the last transformation, keyed by href URI.
    /// </summary>
    public IReadOnlyDictionary<string, string> SecondaryResultDocuments { get; private set; }
        = new Dictionary<string, string>();

    /// <summary>
    /// The principal result of the last transformation as the markup of its tree, before it was
    /// serialized, when <see cref="XsltTransformOptions.KeepResultMarkup"/> asked for it.
    /// </summary>
    internal string? ResultMarkup { get; private set; }

    /// <summary>The principal result as a typed tree; see <see cref="XsltTransformer.PrincipalResultTree"/>.</summary>
    internal XsltResultTree? PrincipalResultTree { get; private set; }

    public XsltTransformEngine(XsltStylesheet stylesheet,
        PhoenixmlDb.XQuery.ISchemaProvider? schemaProvider = null)
        : this(stylesheet, templateIndex: null, schemaProvider)
    {
        // A stylesheet that was not compiled by CompiledStylesheet gets the provisions for a
        // mode with typed="strict" or "lax" here, with the schemas of this engine, before it
        // runs on any entry point. A compiled stylesheet has them from its compile.
        TypedModePatterns.Apply(stylesheet, schemaProvider);
    }

    /// <summary>
    /// An engine for one transformation that uses the template index of a compiled stylesheet,
    /// which is built once and shared (read only) by every transformation of that stylesheet.
    /// </summary>
    internal XsltTransformEngine(XsltStylesheet stylesheet, TemplateIndex? templateIndex,
        PhoenixmlDb.XQuery.ISchemaProvider? schemaProvider)
    {
        ArgumentNullException.ThrowIfNull(stylesheet);
        _stylesheet = stylesheet;
        _templateIndex = templateIndex ?? new TemplateIndex(stylesheet);
        _schemaProvider = schemaProvider;
    }

    /// <summary>
    /// Converts a Uri to string, distinguishing two cases that look similar through .NET's
    /// <see cref="Uri"/> API but need opposite handling:
    /// <list type="bullet">
    ///   <item><b>Windows drive-letter path</b> (e.g. <c>C:\Users\…\file.xsl</c> or
    ///         <c>C:/Users/…/file.xsl</c>) — produces <see cref="Uri.Scheme"/> = "file"
    ///         and <see cref="Uri.OriginalString"/> as the path. We want the proper file
    ///         URI form (<c>file:///C:/Users/…</c>) so <c>doc()</c> on the other side
    ///         can recognize and read the file.</item>
    ///   <item><b>Non-standard scheme URI</b> (e.g. <c>d://tests/</c>) — .NET on Linux
    ///         mangles this to <c>file:///d://tests/</c> via <see cref="Uri.ToString"/>.
    ///         We want to preserve <see cref="Uri.OriginalString"/>.</item>
    /// </list>
    /// The distinguishing pattern: a Windows drive path starts with one ASCII letter
    /// then ":" then "\" or "/". A non-standard scheme URI has a multi-char scheme name
    /// before "://", or uses a single-letter scheme followed by content that doesn't
    /// look like a drive path. The earlier "any colon means scheme mangling" heuristic
    /// caught both cases and broke <c>doc()</c> on Windows (Martin Honnen's report:
    /// <c>localization-base-uri: C:/Users/marti/…/locale/</c> instead of <c>file:///C:/…</c>).
    /// </summary>
    internal static string? UriString(Uri? uri)
    {
        if (uri == null) return null;
        if (uri.Scheme == "file" && !uri.OriginalString.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            // Windows drive-letter path: ASCII letter + ":" + ("\" or "/").
            // Use the canonical file URI form so downstream parsers recognize it.
            if (LooksLikeWindowsDrivePath(uri.OriginalString))
                return uri.AbsoluteUri;
            // Otherwise the original looked like a non-standard URI scheme that .NET
            // mangled. Preserve OriginalString so the original semantics survive.
            if (uri.OriginalString.Contains(':', StringComparison.Ordinal))
                return uri.OriginalString;
        }
        return uri.ToString();
    }

    private static bool LooksLikeWindowsDrivePath(string s)
    {
        // C:\... or C:/... — exactly one ASCII letter, then ':', then '\' or '/'.
        if (s.Length < 3) return false;
        if (!char.IsAsciiLetter(s[0])) return false;
        if (s[1] != ':') return false;
        if (s[2] != '\\' && s[2] != '/') return false;
        // A "://" authority (e.g. "d://tests/") is a scheme-based URI whose single-letter
        // scheme .NET mis-parses as a drive letter — NOT a Windows drive path. Its
        // OriginalString must survive intact rather than be canonicalised to file:///.
        if (s[2] == '/' && s.Length > 3 && s[3] == '/') return false;
        return true;
    }

    /// <summary>
    /// Builds the xsl:with-param list for an initial template from
    /// <see cref="XsltTransformOptions.InitialTemplateParameters"/> and
    /// <see cref="XsltTransformOptions.InitialTunnelParameters"/>.
    /// </summary>
    /// <remarks>
    /// Shared because SIX call sites start a transform — TransformAsync and TransformRawAsync
    /// each reach an initial template via CallTemplateAsync and an initial mode via
    /// ApplyTemplatesAsync — and only TransformAsync passed any parameters. Every site in
    /// TransformRawAsync passed an empty list, so fn:transform's template-params and
    /// tunnel-params were silently dropped on every raw-delivery transform. The template ran and
    /// returned its default, which is why it looked like the options were unimplemented rather
    /// than undelivered.
    ///
    /// The initial-MODE half is the one that matters in practice: XSpec compiles a scenario-level
    /// x:param under an x:context/@mode into template-params, so an entire suite ran with its
    /// parameters missing and terminated on the first assertion that read one.
    /// </remarks>
    private static List<Ast.XsltWithParam> BuildInitialTemplateWithParams(XsltTransformOptions options)
    {
        var withParams = new List<Ast.XsltWithParam>();
        foreach (var (name, value) in options.InitialTemplateParameters)
        {
            withParams.Add(new Ast.XsltWithParam
            {
                Name = name,
                RuntimeValue = value,
                HasRuntimeValue = true,
                FromRuntimeOptions = true
            });
        }
        foreach (var (name, value) in options.InitialTunnelParameters)
        {
            withParams.Add(new Ast.XsltWithParam
            {
                Name = name,
                RuntimeValue = value,
                HasRuntimeValue = true,
                Tunnel = true,
                FromRuntimeOptions = true
            });
        }
        return withParams;
    }

    /// <summary>
    /// Reports XTSE3430 for a streamable-mode rule that is not guaranteed-streamable, unless the
    /// caller asked for tree evaluation. By default only a rule that the modelled rules of
    /// XSLT 3.0 §19.8 find not guaranteed-streamable is reported; under the strict rule, also
    /// one whose verdict depends on a construct the classifier does not model.
    /// </summary>
    private void EnsureStrictStreamability(XsltTransformOptions? options)
    {
        if (options is not ({ DisableStreaming: true } or { StreamingFallback: true })
            && StrictStreamability.Finding(_stylesheet, certainOnly: options is not { StrictStreamability: true }) is { } finding)
            throw new XsltException(finding.Message, finding.Location);
    }

    /// <summary>
    /// Transforms <paramref name="source"/>, a node of an <see cref="XdmInMemoryStore"/> or a node
    /// that no store holds. The transformation reads the source's tree in the source's store
    /// (<see cref="XdmNode.Store"/>), and constructs its nodes there; for a node that no store
    /// holds, in a new <see cref="XdmInMemoryStore"/>.
    /// </summary>
    /// <remarks>
    /// The engine reads a source's tree (keys, <c>xsl:number</c>, <c>root()</c>, accumulators) only
    /// in an <see cref="XdmInMemoryStore"/>. With no store, this method gave wrong results for a node
    /// of another store (<c>key()</c> found nothing, <c>xsl:number</c> counted one node), and a
    /// stylesheet that constructed nodes failed (a path into a temporary tree, an XPath element
    /// constructor, <c>fn:json-to-xml</c>).
    /// </remarks>
    /// <exception cref="InvalidOperationException">
    /// <paramref name="source"/> is a node of another store, such as an <c>XdmDocumentStore</c>.
    /// Load the source into an <see cref="XdmInMemoryStore"/>, or use <see cref="PhoenixmlDb.Xslt.XsltTransformer"/>.
    /// </exception>
    public Task<string> TransformAsync(XdmNode source, XsltTransformOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        var store = source.Store switch
        {
            null => new XdmInMemoryStore(),
            XdmInMemoryStore own => own,
            // A node of a temporary tree of an earlier transformation: its tree is found through
            // the store of that transformation (xslt#516).
            TemporaryTreeStore tree => tree.Main,
            var other => throw new InvalidOperationException(
                $"The source node is a node of a {other.GetType().Name}, not of an XdmInMemoryStore. The "
                + "transformation reads the source's tree only in an XdmInMemoryStore (keys, xsl:number, root(), "
                + "accumulators). Load the source into an XdmInMemoryStore, or use XsltTransformer with "
                + "XdmSequence.OfNode(node, store)."),
        };
        return TransformAsync(source, options, store);
    }

    /// <summary>
    /// Runs a transformation on the large stack, in the implicit timezone the options ask for
    /// (<see cref="XsltTransformOptions.ImplicitTimezone"/>). The timezone is in effect for
    /// this transformation only: others that run at the same time have their own.
    /// </summary>
    private static Task<T> RunInImplicitTimezone<T>(XsltTransformOptions? options, Func<Task<T>> transformation)
    {
        if (options?.ImplicitTimezone is not { } zone)
            return LargeStack.Run(transformation);
        return LargeStack.Run(async () =>
        {
            using (PhoenixmlDb.Xdm.ImplicitTimezone.Use(zone))
            {
                return await transformation().ConfigureAwait(false);
            }
        });
    }

    private static Task<bool> RunInImplicitTimezone(XsltTransformOptions? options, Func<Task> transformation)
        => RunInImplicitTimezone(options, async () => { await transformation().ConfigureAwait(false); return true; });

    internal Task<string> TransformAsync(XdmNode source, XsltTransformOptions? options, XdmInMemoryStore? nodeStore)
        => RunInImplicitTimezone(options, () => TransformOnCurrentStackAsync(source, options, nodeStore));

    private async Task<string> TransformOnCurrentStackAsync(XdmNode source, XsltTransformOptions? options, XdmInMemoryStore? nodeStore)
    {
        EnsureStrictStreamability(options);
        ArgumentNullException.ThrowIfNull(source);
        options ??= new XsltTransformOptions();

        var outputBuilder = new StringBuilder();
        var context = new DefaultXsltExecutionContext(
            _stylesheet,
            _templateIndex,
            source,
            outputBuilder,
            options,
            nodeStore,
            _schemaProvider);
        context.Owner = this;
        _runtimeCharacterMaps.Clear();

        // The focus for global variables (XSLT 3.0 §5.4.1) is the global context item. That is a
        // separate item when the caller supplied one, and otherwise the source document. It is
        // absent when there is no source document, and when the source is the streamed input of
        // a streamable initial mode (§2.3.2), also when the engine reads that input into a tree
        // because the streaming pass cannot answer the stylesheet: the result must not depend on
        // that choice. A global that reads an absent context item raises XPDY0002, as in the
        // streaming pass and as Saxon-EE does; it took the whole document instead.
        var separateGlobalFocus = ResolveGlobalContextItem(options, nodeStore, context);
        var pushGlobalFocus = separateGlobalFocus != null || !options.HasSourceDocument || options.SourceIsStreamed;
        if (pushGlobalFocus)
            PushGlobalFocus(context, separateGlobalFocus);

        // Initialize global parameters and variables in dependency order
        await InitializeGlobalsInDependencyOrderAsync(context, outputBuilder).ConfigureAwait(false);

        if (pushGlobalFocus)
            context.PopContextItem();

        // Bind initial parameters as global variables (overriding stylesheet defaults)
        BindExternalParameters(context, options);

        // XTDE0050: Check that all required global parameters have been supplied
        foreach (var param in _stylesheet.Parameters)
        {
            if (param.Required && !options.InitialParameters.ContainsKey(param.Name))
                throw new XsltException($"XTDE0050: Required parameter ${param.Name.LocalName} was not supplied");
        }

        // xsl:global-context-item enforcement
        EnforceGlobalContextItem(options);

        // xsl:global-context-item type checking
        CheckGlobalContextItemType(
            separateGlobalFocus ?? (options.HasSourceDocument && !options.SourceIsStreamed ? source : null), nodeStore);

        // Pre-compute accumulators on the source document if the initial mode specifies use-accumulators.
        // This happens after globals (accumulator initial values may reference parameters) but before
        // template application (templates and global variables may access accumulator values via
        // accumulator-before/after functions).
        if (source is XdmDocument sourceDoc && nodeStore != null && _stylesheet.Accumulators.Count > 0)
        {
            var initialModeKey = options.InitialMode ?? new QName(NamespaceId.None, "");
            if (_stylesheet.Modes.TryGetValue(initialModeKey, out var modeDecl))
            {
                List<XsltAccumulator>? accumulators = null;
                if (modeDecl.UseAllAccumulators)
                {
                    accumulators = _stylesheet.Accumulators.Values.ToList();
                }
                else if (modeDecl.UseAccumulatorNames.Count > 0)
                {
                    accumulators = new List<XsltAccumulator>();
                    foreach (var accName in modeDecl.UseAccumulatorNames)
                    {
                        if (_stylesheet.Accumulators.TryGetValue(accName, out var acc))
                            accumulators.Add(acc);
                    }
                }
                if (accumulators is { Count: > 0 })
                {
                    await context.PreComputeAccumulatorsAsync(sourceDoc, accumulators, nodeStore).ConfigureAwait(false);
                }
            }
        }

        // Check if output method is JSON or Adaptive — enable sequence collection
        var principalOutput = _stylesheet.PrincipalOutput;
        var isJsonOutput = principalOutput?.EffectiveMethod is OutputMethod.Json or OutputMethod.Adaptive or OutputMethod.Csv;
        if (principalOutput?.EffectiveMethod == OutputMethod.Adaptive)
            context.BeginOrderedSequenceCollection();
        else if (isJsonOutput)
            context.BeginSequenceCollection();

        // §5.7.2 sequence normalization: the item-separator serialization parameter
        // declared on the principal xsl:output governs the whole result sequence, so
        // seed the override before the entry point runs. Adjacent atomic items in the
        // result sequence are then joined with this string (no extra whitespace).
        // Absent (null / "#absent" merge sentinel) leaves the legacy single-space
        // default in place. Instruction-level item-separator save/restores this field
        // for its own content (see SequenceCore item-separator handling), so nested
        // overrides still win locally. See W3C decl/output output-0703/0709/0718/0719.
        // The item-separator that governs the whole principal result sequence comes ONLY from the
        // unnamed (principal) xsl:output declaration. A NAMED xsl:output is a named output definition
        // referenced by xsl:result-document/@format and must never seed the principal sequence, even
        // when it is the stylesheet's only output declaration (insn/result-document/result-document-0305).
        var principalUnnamedOutput = _stylesheet.Outputs.FirstOrDefault(o => o.Name == null);
        if (principalUnnamedOutput?.ItemSeparator is { } principalItemSeparator && principalItemSeparator != "#absent")
            context.SeedItemSeparatorOverride(principalItemSeparator);

        // If an initial function is specified, call it directly (XSLT 3.0 "call function" invocation)
        if (options.InitialFunction != null)
        {
            var funcName = options.InitialFunction.Value;
            var arity = options.InitialFunctionArguments.Count;
            var funcKey = (funcName, arity);
            if (!_stylesheet.Functions.TryGetValue(funcKey, out var func))
                throw new XsltException(
                    $"XTDE0041: No public stylesheet function '{funcName.LocalName}' with arity {arity} is available");
            if (!IsInvocableAsInitialFunction(func))
                throw new XsltException(
                    $"XTDE0041: Stylesheet function '{funcName.LocalName}' is not public");
            // Mirror the TransformRawAsync path (line ~637): if any args arrived as
            // CrossStoreNodeRef wrappers (outer XQuery passed nodes across the engine
            // boundary), re-parse into this engine's node store so xsl:evaluate can
            // navigate children/attributes. Without this they reach the function as
            // opaque CrossStoreNodeRef items and xpath axis steps throw XPTY0020.
            IReadOnlyList<object?> initialFuncArgs = TranslateNodeArgumentsToLocalStore(
                options.InitialFunctionArguments, context);
            var result = await context.CallXsltFunctionAsync(func, initialFuncArgs).ConfigureAwait(false);
            if (options.ReturnRawXdm)
            {
                // delivery-format='raw' from fn:transform: callers want the typed XDM
                // value end-to-end (booleans, maps, nodes…). Skip the text serialization
                // path that would otherwise stringify and lose the type. Found in Martin
                // Honnen's testing of fn:transform with initial-function returning
                // xs:boolean from xsl:evaluate.
                // Wrap any node items as CrossStoreNodeRef so the caller can re-anchor
                // them in its store — inner-store NodeIds don't resolve outside.
                options.RawResult.Value = WrapNodesForCrossStoreTransport(result, context);
            }
            else
            {
                // Default path: serialize the function result to the output
                context.SerializeFunctionResult(result, outputBuilder);
            }
        }
        // If an initial template is specified, call it directly instead of applying templates
        // Also auto-detect xsl:initial-template from the parsed stylesheet
        else if (options.InitialTemplate != null || (!options.HasSourceDocument && NoInitialMatchSelection(options) && _stylesheet.NamedTemplates.Keys.Any(IsDefaultInitialTemplate)))
        {
            var initialTemplate = options.InitialTemplate;
            if (initialTemplate == null)
            {
                initialTemplate = _stylesheet.NamedTemplates.Keys.First(IsDefaultInitialTemplate);
            }

            // XTDE0040: Check that initial template is public (in packages).
            // A package top-level named template defaults to PRIVATE visibility (the
            // parser's effective-Visibility default of public is a non-package
            // workaround), so only a template with an EXPLICIT visibility of public or
            // final — whether declared inline or raised by xsl:expose — is eligible as
            // an entry point. See W3C decl/package package-001a/001b, decl/accept
            // accept-001a.
            if (context.FindNamedTemplate(initialTemplate.Value) is null)
                throw InitialTemplateNotFound(initialTemplate.Value);
            if (_stylesheet.IsPackage
                && _stylesheet.NamedTemplates.TryGetValue(initialTemplate.Value, out var tmpl)
                && !IsEntryPointVisible(tmpl))
                throw new XsltException($"XTDE0040: Initial template '{initialTemplate.Value.LocalName}' is not public");

            // Convert initial template parameters to xsl:with-param entries.
            // Only pass explicitly-set template params; global InitialParameters are set as
            // stylesheet-level variables separately and should NOT be passed as with-params.
            var withParams = BuildInitialTemplateWithParams(options);
            // A required parameter the invocation does not supply is the dynamic XTDE0700 here:
            // there is no xsl:call-template for the static XTSE0690 to point at (error-0700b).
            if (context.FindNamedTemplate(initialTemplate.Value) is { } initial)
            {
                foreach (var p in initial.Parameters)
                {
                    if (p.Required && !p.Tunnel && !withParams.Any(w => !w.Tunnel && w.Name.Equals(p.Name)))
                        throw new XsltException($"XTDE0700: Required parameter ${p.Name.LocalName} of the initial template is not supplied");
                }
            }
            // When calling an initial template with no source document, the context item
            // should be absent per XSLT 3.0 §2.3
            if (!options.HasSourceDocument)
                context.PushContextItem(PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus, 0, 0);
            await context.CallTemplateAsync(initialTemplate.Value, withParams).ConfigureAwait(false);
            if (!options.HasSourceDocument)
                context.PopContextItem();
        }
        else
        {
            // XTDE0040: with no source document, no initial template (or auto-detected
            // xsl:initial-template), no initial function, and no initial mode / match
            // selection, there is nothing to apply templates to — the invocation has no
            // eligible entry point. An empty package invoked this way must be rejected
            // rather than silently producing empty output. See W3C decl/package
            // package-914a (any-of XTDE0040 / XTDE0044).
            if (!options.HasSourceDocument && !options.InitialMode.HasValue
                && options.InitialModeSelect == null && options.InitialModeSelectValue == null)
                throw new XsltException("XTDE0040: The invocation supplies no source document, initial template, initial function, or initial mode");

            // XTDE0044: It is a dynamic error if the invocation of the stylesheet specifies
            // an initial mode and no initial match selection is supplied.
            if (options.InitialMode.HasValue && !options.HasSourceDocument
                && options.InitialModeSelect == null && options.InitialModeSelectValue == null)
                throw new XsltException("XTDE0044: The invocation of the stylesheet specifies an initial mode but no initial match selection is supplied");

            // Apply templates to the document node itself (XSLT semantics: initial match is against "/")
            // If no explicit initial mode was requested, use the stylesheet's default-mode.
            var effectiveInitialMode = EffectiveInitialMode(options.InitialMode);
            RequireEligibleInitialMode(options.InitialMode);

            // Build with-params from initial template/mode parameters
            var applyWithParams = BuildInitialTemplateWithParams(options);

            // If InitialModeSelect is specified, evaluate it and apply templates to the result
            if (options.InitialModeSelect != null || options.InitialModeSelectValue != null)
            {
                var selectExpr = BuildInitialModeSelectExpression(context, options);
                await context.ApplyTemplatesAsync(
                    selectExpr,
                    effectiveInitialMode,
                    [],
                    applyWithParams).ConfigureAwait(false);
            }
            else
            {
                await context.ApplyTemplatesAsync(
                    ContextItemExpression.Instance, // select="." yields the document node
                    effectiveInitialMode,
                    [],
                    applyWithParams).ConfigureAwait(false);
            }
        }

        // For JSON/Adaptive output: collect sequence items and serialize as JSON
        if (isJsonOutput)
        {
            FinalizeJsonOutput(context, outputBuilder, principalOutput, nodeStore, options);
        }

        // Capture secondary result documents from this transform
        SecondaryResultDocuments = context.SecondaryResults;

        var output = outputBuilder.ToString();
        PrincipalResultTree = context.BuildPrincipalResultTree(output) is { } resultTree && context._nodeStore is { } resultNodes
            ? new XsltResultTree(resultTree, resultNodes)
            : null;

        // Apply output method post-processing
        // When result-document claimed primary output with a named format, use that declaration
        var outputDecl = context.PrimaryOutputMatchedDeclaration ?? _stylesheet.PrincipalOutput;
        if (options.KeepResultMarkup)
            ResultMarkup = output;
        return FinalizeOutput(output, outputDecl, context.PrincipalOutputCharacterMaps, FinalizeKind.Primary, context.AllowedOutputMethods,
            explicitResultDocument: context.PrimaryOutputClaimedByResultDocument);
    }

    /// <summary>
    /// Identifies which delivery path invoked <see cref="FinalizeOutput"/>. Later tasks may
    /// branch on this; the post-processing body is currently identical for all kinds.
    /// </summary>
    internal enum FinalizeKind { Primary, ResultDocument, StreamingSink, StreamingBuffered }

    /// <summary>
    /// Validates the serialization parameters of an <see cref="XsltOutput"/> declaration
    /// against the W3C XSLT/XQuery Serialization 4.0 constraints, raising the relevant
    /// serialization error before any output is delivered. Mirrors the checks performed by
    /// <c>PhoenixmlDb.XQuery.XQueryResultSerializer</c> so both engines behave identically.
    /// The checks that depend on the result itself are <see cref="ValidateResultShape"/>.
    /// </summary>
    private static void ValidateSerializationDeclaration(XsltOutput outputDecl)
    {
        var method = outputDecl.EffectiveMethod;

        // SESU0007: an output encoding is requested that the serializer cannot produce.
        // UTF-8/UTF-16 are always supported; any other name is validated against the
        // runtime's encoding registry. An unknown name (e.g. "XXX-xx") is a serialization
        // error. (Serialization 4.0 §5.1.2.)
        if (!string.IsNullOrEmpty(outputDecl.Encoding))
        {
            var enc = outputDecl.Encoding.Trim();
            var isUtf = enc.Equals("UTF-8", StringComparison.OrdinalIgnoreCase)
                || enc.Equals("UTF-16", StringComparison.OrdinalIgnoreCase);
            if (!isUtf)
            {
                bool supported;
                try { supported = System.Text.Encoding.GetEncoding(enc) != null; }
                catch (ArgumentException) { supported = false; }
                if (!supported)
                    throw new XsltException(
                        $"SESU0007: The requested output encoding '{enc}' is not supported by the serializer");
            }
        }

        // SESU0011: an unsupported normalization-form is requested. NFC/NFD/NFKC/NFKD and
        // "none" are supported; anything else (including "fully-normalized") is an error.
        if (!string.IsNullOrEmpty(outputDecl.NormalizationForm))
        {
            var nf = outputDecl.NormalizationForm.Trim();
            var supported = nf.Equals("NFC", StringComparison.OrdinalIgnoreCase)
                || nf.Equals("NFD", StringComparison.OrdinalIgnoreCase)
                || nf.Equals("NFKC", StringComparison.OrdinalIgnoreCase)
                || nf.Equals("NFKD", StringComparison.OrdinalIgnoreCase)
                || nf.Equals("none", StringComparison.OrdinalIgnoreCase);
            if (!supported)
                throw new XsltException(
                    $"SESU0011: The requested normalization-form '{nf}' is not supported by the serializer");
        }

        // SEPM0009: omit-xml-declaration="yes" conflicts with a standalone value other than
        // "omit", OR with (version != 1.0 AND doctype-system specified).
        // The omit-xml-declaration and standalone serialization parameters apply only to the
        // xml and xhtml output methods; for text/html/json/adaptive no XML declaration is ever
        // emitted, so the conflict cannot arise and SEPM0009 must not be raised. When a named
        // xsl:output overrides another across import precedence (method="text" winning over an
        // imported method="html"), the surviving standalone/omit values are inert and must not
        // trip this check (insn/result-document/result-document-0239).
        if (outputDecl.OmitXmlDeclaration == true && method is OutputMethod.Xml or OutputMethod.Xhtml)
        {
            if (outputDecl.Standalone.HasValue)
                throw new XsltException(
                    "SEPM0009: omit-xml-declaration=\"yes\" cannot be combined with a standalone value other than omit");
            var version = outputDecl.Version ?? "1.0";
            if (version != "1.0" && outputDecl.DoctypeSystem != null)
                throw new XsltException(
                    "SEPM0009: omit-xml-declaration=\"yes\" cannot be combined with version other than 1.0 when doctype-system is specified");
        }

        // SEPM0010: undeclare-prefixes="yes" requires XML output version 1.1; combining it
        // with version 1.0 is a serialization error.
        if (outputDecl.UndeclarePrefixes == true
            && method is OutputMethod.Xml or OutputMethod.Xhtml
            && (outputDecl.Version ?? "1.0") == "1.0")
        {
            throw new XsltException(
                "SEPM0010: undeclare-prefixes=\"yes\" cannot be combined with output version 1.0");
        }

    }

    /// <summary>
    /// The checks that depend on the result: SEPM0004 (one document element) and SERE0015 (a '>'
    /// in a processing instruction of the html method). A streamed result is checked as it is
    /// written (StreamedResultFinalizer).
    /// </summary>
    internal static void ValidateResultShape(string output, XsltOutput outputDecl)
    {
        var method = outputDecl.EffectiveMethod;
        // SEPM0004: standalone (yes/no) or doctype-system requires the result to be a single
        // well-formed document element. A result with zero, or more than one, top-level
        // element (or top-level non-whitespace text) cannot be serialized this way.
        if (method is OutputMethod.Xml or OutputMethod.Xhtml
            && (outputDecl.Standalone.HasValue || outputDecl.DoctypeSystem != null)
            && !ResultIsSingleDocumentElement(output))
        {
            throw new XsltException(
                "SEPM0004: standalone or doctype-system requires a result that is a single well-formed document element");
        }

        // SERE0015: the HTML output method terminates a processing instruction with a bare '>'
        // (not '?>'), so a '>' inside PI content cannot be represented and is a serialization
        // error (Serialization 4.0 §8.1 / output-0196). Checked here, before HTML post-processing
        // rewrites PIs, while they are still in <?name content?> form.
        if (method == OutputMethod.Html && ProcessingInstructionContentContainsGt(output))
        {
            throw new XsltException(
                "SERE0015: a '>' character appears within a processing instruction serialized with the HTML output method");
        }
    }

    /// <summary>
    /// Scans a serialized result-tree string for a processing instruction whose content
    /// (between the target name and the closing <c>?&gt;</c>) contains a <c>&gt;</c> character.
    /// CDATA sections and comments are skipped so a <c>&gt;</c> in ordinary data is not mistaken
    /// for PI content. Used to enforce SERE0015 for the HTML output method.
    /// </summary>
    private static bool ProcessingInstructionContentContainsGt(string output)
    {
        var i = 0;
        var n = output.Length;
        while (i < n)
        {
            var c = output[i];
            if (c != '<') { i++; continue; }
            var rest = output.AsSpan(i);
            if (rest.StartsWith("<!--".AsSpan(), StringComparison.Ordinal))
            {
                var end = output.IndexOf("-->", i + 4, StringComparison.Ordinal);
                i = end < 0 ? n : end + 3;
                continue;
            }
            if (rest.StartsWith("<![CDATA[".AsSpan(), StringComparison.Ordinal))
            {
                var end = output.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                i = end < 0 ? n : end + 3;
                continue;
            }
            if (i + 1 < n && output[i + 1] == '?')
            {
                var end = output.IndexOf("?>", i + 2, StringComparison.Ordinal);
                if (end < 0) return false;
                // Content spans [i+2, end); a '>' anywhere in it is illegal for HTML PIs.
                if (output.AsSpan(i + 2, end - (i + 2)).IndexOf('>') >= 0)
                    return true;
                i = end + 2;
                continue;
            }
            i++;
        }
        return false;
    }

    /// <summary>
    /// Determines whether a serialized result-tree string consists of exactly one top-level
    /// element (with only whitespace, comments or processing instructions around it), i.e. it
    /// forms a well-formed XML document. Used to enforce SEPM0004.
    /// </summary>
    private static bool ResultIsSingleDocumentElement(string output)
    {
        int depth = 0;
        int topElements = 0;
        bool topLevelText = false;
        int i = 0;
        int n = output.Length;
        while (i < n)
        {
            char c = output[i];
            if (c == '<')
            {
                var rest = output.AsSpan(i);
                if (rest.StartsWith("<!--".AsSpan(), StringComparison.Ordinal))
                {
                    int end = output.IndexOf("-->", i + 4, StringComparison.Ordinal);
                    i = end < 0 ? n : end + 3;
                    continue;
                }
                if (rest.StartsWith("<![CDATA[".AsSpan(), StringComparison.Ordinal))
                {
                    if (depth == 0) topLevelText = true;
                    int end = output.IndexOf("]]>", i + 9, StringComparison.Ordinal);
                    i = end < 0 ? n : end + 3;
                    continue;
                }
                if (i + 1 < n && output[i + 1] == '!') // DOCTYPE or other declaration
                {
                    int endg = output.IndexOf('>', i);
                    i = endg < 0 ? n : endg + 1;
                    continue;
                }
                if (i + 1 < n && output[i + 1] == '?') // PI / xml declaration
                {
                    int end = output.IndexOf("?>", i + 2, StringComparison.Ordinal);
                    i = end < 0 ? n : end + 2;
                    continue;
                }
                if (i + 1 < n && output[i + 1] == '/') // end tag
                {
                    depth--;
                    int endg = output.IndexOf('>', i);
                    i = endg < 0 ? n : endg + 1;
                    continue;
                }
                // start tag
                if (depth == 0) topElements++;
                int te = i + 1;
                while (te < n && output[te] != '>')
                {
                    if (output[te] == '"' || output[te] == '\'')
                    {
                        char q = output[te];
                        te++;
                        while (te < n && output[te] != q) te++;
                    }
                    te++;
                }
                bool selfClose = te > 0 && te <= n && te - 1 >= 0 && te - 1 < n && output[te - 1] == '/';
                if (!selfClose) depth++;
                i = te < n ? te + 1 : n;
                continue;
            }
            if (depth == 0 && !char.IsWhiteSpace(c)) topLevelText = true;
            i++;
        }
        return topElements == 1 && !topLevelText;
    }

    /// <summary>
    /// SESU0013: the html and xhtml output methods take a version this processor can actually
    /// serialize — HTML 4.0/4.01/5 and XHTML 1.0/1.1/5. An unsupported one (version="0.0") was
    /// accepted in silence and the result serialized as if nothing had been asked for, so a
    /// stylesheet requesting a version we cannot produce got output that merely looked fine
    /// (W3C decl/output output-0194).
    /// </summary>
    private static void RequireSupportedHtmlVersion(XsltOutput? outputDecl)
    {
        if (outputDecl?.Version is not { Length: > 0 } version
            || outputDecl.EffectiveMethod is not (OutputMethod.Html or OutputMethod.Xhtml))
            return;
        if (!decimal.TryParse(version, System.Globalization.NumberStyles.Number,
                System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            || parsed is not (1.0m or 1.1m or 4.0m or 4.01m or 5.0m))
        {
            throw new XsltException(
                $"SESU0013: The {(outputDecl.EffectiveMethod == OutputMethod.Html ? "html" : "xhtml")} output method does not support version '{version}'");
        }
    }


    /// <summary>The serialization method's name as the specifications spell it (e.g. "xhtml").</summary>
    private static string MethodName(OutputMethod method) => method switch
    {
        OutputMethod.Xml => "xml",
        OutputMethod.Html => "html",
        OutputMethod.Xhtml => "xhtml",
        OutputMethod.Text => "text",
        OutputMethod.Json => "json",
        OutputMethod.Adaptive => "adaptive",
        OutputMethod.Csv => "csv",
        _ => method.ToString(),
    };

    internal string FinalizeOutput(string output, XsltOutput? outputDecl, IReadOnlyList<QName>? resultDocCharacterMaps, FinalizeKind kind,
        IReadOnlySet<OutputMethod>? allowedMethods = null, bool explicitResultDocument = false)
    {
        // The steps are split so that a result written while the transformation streams goes
        // through the same ones, a piece at a time (StreamedResultFinalizer, xslt#575).
        var plan = PlanFinalize(output, outputDecl, resultDocCharacterMaps, kind, allowedMethods, explicitResultDocument);
        if (plan.Decl != null)
            ValidateResultShape(output, plan.Decl);
        output = ApplyMarkupSteps(output, plan);
        output = ApplyContentSteps(output, plan);
        output = ApplyProlog(output, plan);
        return ApplyFinalSteps(output, plan);
    }

    /// <summary>
    /// What <see cref="FinalizeOutput"/> does to a result: the output declaration it is serialized
    /// with (after the default method is chosen), and whether its document element is foreign to
    /// the xhtml method.
    /// </summary>
    internal sealed record FinalizePlan(XsltOutput? Decl, FinalizeKind Kind, bool ForeignXhtmlRoot, IReadOnlyList<QName>? ResultDocCharacterMaps);

    /// <summary>
    /// Decides the plan and checks the output declaration. <paramref name="head"/> is the result,
    /// or as much of it as holds the document element's start tag: nothing after it is read.
    /// </summary>
    internal FinalizePlan PlanFinalize(string head, XsltOutput? outputDecl, IReadOnlyList<QName>? resultDocCharacterMaps, FinalizeKind kind,
        IReadOnlySet<OutputMethod>? allowedMethods, bool explicitResultDocument)
    {
        RequireSupportedHtmlVersion(outputDecl);
        // Default output method (Serialization 4.0 §Default Output Method): when no method was
        // specified on xsl:output, a serialized result whose document element is `html` resolves to
        // the html method (html element in no namespace) or the xhtml method (html element in the
        // XHTML namespace) instead of falling back to xml; that in turn applies the Content-Type
        // meta, HTML5 doctype, and html indentation default (output-0715 / output-0130). An explicit
        // method always wins, so only resolve when Method is absent.
        //
        // STREAMING SAFETY: this resolution is deliberately restricted to FinalizeKind.Primary — the
        // normal, fully-buffered non-streamed result. The streamed/LRE for-each-group path buffers
        // and finalizes under FinalizeKind.StreamingBuffered, and MUST NOT pick up the html/xhtml
        // treatment: doing so previously indented streamed <html>-rooted output and inserted a meta,
        // which regressed the su-absorbing streaming set and the for-each-group unit test. Streamed
        // results therefore keep their existing (xml-default) serialization byte-for-byte.
        if (kind == FinalizeKind.Primary
            && (outputDecl == null || outputDecl.Method == null)
            && ResolveDefaultOutputMethod(head) is OutputMethod defaultedMethod
            && !(defaultedMethod == OutputMethod.Xhtml && !explicitResultDocument && IsVersion10(_stylesheet.Version)))
        {
            outputDecl = outputDecl?.CloneWithMethod(defaultedMethod)
                ?? new XsltOutput { Method = defaultedMethod };
        }

        // The host's allow-list is checked here, on the method this result is actually
        // serialized with: every delivery path (principal, result-document, streamed) ends here,
        // after the default-method rule above and any run-time result-document method.
        if (allowedMethods != null)
        {
            var method = outputDecl?.EffectiveMethod ?? OutputMethod.Xml;
            if (!allowedMethods.Contains(method))
                throw new XsltException(
                    $"SEPM0016: The {MethodName(method)} output method is not permitted for this transformation " +
                    "(XsltTransformOptions.AllowedOutputMethods)");
        }

        // A document (root) element in a namespace other than XHTML is "foreign" to the XHTML
        // output method (Serialization 3.0 §XHTML): it is serialized by XML rules, so it gets no
        // HTML empty-element minimization, no Content-Type meta, and no HTML5 DOCTYPE. An element
        // in no namespace preserves the engine's existing lenient handling (treated as XHTML).
        bool foreignXhtmlRoot = false;
        if (outputDecl != null)
        {
            // W3C Serialization 4.0 parameter validation. These serialization errors are
            // raised before any output is produced, matching PhoenixmlDb.XQuery's serializer
            // (SEPM0004 / SESU0007 / SESU0011 / SEPM0009 / SEPM0010).
            ValidateSerializationDeclaration(outputDecl);

            if (outputDecl.EffectiveMethod == OutputMethod.Xhtml)
            {
                var rootNs = GetRootElementNamespace(head);
                foreignXhtmlRoot = rootNs.Length > 0 && rootNs != "http://www.w3.org/1999/xhtml";
            }
        }
        return new FinalizePlan(outputDecl, kind, foreignXhtmlRoot, resultDocCharacterMaps);
    }

    /// <summary>The steps on the markup: the text method's strip, or the result writer (html forms, Content-Type meta, indentation).</summary>
    internal static string ApplyMarkupSteps(string output, FinalizePlan plan)
    {
        var outputDecl = plan.Decl;
        if (outputDecl == null)
            return output;
        if (outputDecl.EffectiveMethod == OutputMethod.Text)
        {
            // Text output: strip all markup, return only text content.
            // The secondary xsl:result-document path (FinalizeKind.ResultDocument) has already
            // stripped its text content WITHOUT sentinel protection, so re-stripping here would
            // re-process decoded markup characters and corrupt the output. Skip the strip for
            // that path; the primary result-document path uses FinalizeKind.Primary (and sentinel
            // escaping), so it still strips correctly here.
            return plan.Kind != FinalizeKind.ResultDocument ? DefaultXsltExecutionContext.StripXmlMarkup(output) : output;
        }
        return ResultWriter.Write(output, MarkupSteps(plan));
    }

    /// <summary>The result writer's steps for a plan whose method is not text.</summary>
    internal static ResultWriter.Steps MarkupSteps(FinalizePlan plan)
    {
        var outputDecl = plan.Decl!;
        var foreignXhtmlRoot = plan.ForeignXhtmlRoot;
        // HTML/XHTML methods: elements in the HTML5 content namespaces (XHTML, SVG, MathML)
        // that are bound via a prefix in the result tree are serialized in the conventional
        // default-namespace form — local element name + default xmlns declaration — and the
        // namespace declarations for those three namespaces are prefix-normalized away
        // (Serialization 3.0 XHTML output method; output-0211/0221/0225/0226, output-0602a/
        // 0602b/0603a). The HTML method performs the same prefix normalization as XHTML (W3C
        // decl/output MHK ruling 2019-04-11: the spec is inadequate for HTML here and the
        // XHTML rules are treated as definitive). It comes before the void-element forms and
        // the DOCTYPE, so they see the local names. Foreign-namespace elements keep their
        // prefixes (XML rules). The Content-Type meta goes in <head> when include-content-type
        // is yes (the default). Indentation: per XSLT 3.0 §20 the default is yes for
        // html/xhtml, no for xml. The result writer does all of these in one pass.
        var html = outputDecl.EffectiveMethod is OutputMethod.Html or OutputMethod.Xhtml && !foreignXhtmlRoot;
        var effectiveIndent = outputDecl.Indent
            ?? (outputDecl.EffectiveMethod is OutputMethod.Html or OutputMethod.Xhtml);
        // With an html-version of 5.0 or more given, prefix normalization also applies under a document
        // element outside the XHTML namespace, as Saxon-HE 10.9 does it (the XHTML namespace dropped
        // from that element, its XHTML descendants declaring it again).
        var html5 = outputDecl.EffectiveMethod == OutputMethod.Xhtml && Html5DoctypeApplies(outputDecl);
        var steps = new ResultWriter.Steps(
            outputDecl.EffectiveMethod,
            RedefaultNamespaces: html || html5,
            HtmlForms: html,
            ContentTypeMeta: html && outputDecl.IncludeContentType != false ? outputDecl : null,
            Indent: effectiveIndent && outputDecl.EffectiveMethod is OutputMethod.Xml or OutputMethod.Xhtml or OutputMethod.Html,
            outputDecl.SuppressIndentation,
            outputDecl.IndentStyle,
            Html5: html5);
        return steps;
    }

    /// <summary>
    /// Whether <see cref="ApplyContentSteps"/> returns every text unchanged for this plan: no
    /// character map, no normalization form, no encoding named for a markup method.
    /// </summary>
    internal static bool ContentStepsChangeNothing(FinalizePlan plan)
        => plan.Decl?.UseCharacterMaps is not { Count: > 0 }
           && plan.ResultDocCharacterMaps is not { Count: > 0 }
           && (plan.Decl?.NormalizationForm is null
               || plan.Decl.NormalizationForm.Trim().Equals("none", StringComparison.OrdinalIgnoreCase))
           && (string.IsNullOrEmpty(plan.Decl?.Encoding)
               || plan.Decl.EffectiveMethod is not (OutputMethod.Xml or OutputMethod.Xhtml or OutputMethod.Html)
               || RepresentsAllOfUnicode(plan.Decl.Encoding));

    // The UTF encodings, for which EscapeUnrepresentableCharacters returns its text as it is.
    private static bool RepresentsAllOfUnicode(string encodingName)
    {
        try
        {
            return System.Text.Encoding.GetEncoding(encodingName).CodePage is 65001 or 1200 or 1201 or 12000 or 12001;
        }
        catch (ArgumentException)
        {
            return true; // EscapeUnrepresentableCharacters returns the text unchanged for an unknown name too
        }
    }

    /// <summary>The steps on the characters of the result: character maps, Unicode normalization, and references for what the encoding cannot represent.</summary>
    internal string ApplyContentSteps(string output, FinalizePlan plan)
    {
        var outputDecl = plan.Decl;
        var resultDocCharacterMaps = plan.ResultDocCharacterMaps;
        // Apply character maps: merge xsl:output maps with xsl:result-document maps.
        // Per XSLT 3.0 §20: result-document maps supplement and take precedence.
        // Character maps are LOCAL to the package that declared the xsl:output referencing
        // them: when outputDecl came from a used package, resolve its use-character-maps in
        // that package's registry, not the principal's (use-package-108 / use-package-108b).
        var charMaps = outputDecl?.PackageStylesheet?.CharacterMaps ?? _stylesheet.CharacterMaps;
        // Merge in any character maps loaded at runtime from an xsl:result-document parameter-document
        // (§27.1). These live outside the compiled stylesheet's map table because their URI is an AVT
        // resolved at runtime (result-document-1406). The union is taken lazily so the common no-runtime
        // case keeps referencing the compiled table directly.
        if (_runtimeCharacterMaps.Count > 0)
        {
            var merged = new Dictionary<QName, XsltCharacterMap>(charMaps);
            foreach (var (k, v) in _runtimeCharacterMaps)
                merged[k] = v;
            charMaps = merged;
        }
        if (charMaps.Count > 0)
        {
            var outputMaps = outputDecl?.UseCharacterMaps;
            var rdMaps = resultDocCharacterMaps;
            if ((outputMaps != null && outputMaps.Count > 0) || (rdMaps != null && rdMaps.Count > 0))
            {
                // Build merged list: output maps first, then result-document maps (later ones override)
                var mergedMaps = new List<QName>();
                if (outputMaps != null) mergedMaps.AddRange(outputMaps);
                if (rdMaps != null) mergedMaps.AddRange(rdMaps);
                // When a normalization-form is in effect, bracket each replacement so the
                // normalization pass below leaves character-map output alone (character-map-025/028).
                output = ApplyCharacterMaps(output, mergedMaps, outputDecl?.EffectiveMethod ?? OutputMethod.Xml,
                    protectMappedOutput: outputDecl?.NormalizationForm != null, charMaps: charMaps);
            }
        }

        // Apply Unicode normalization if specified. Character-map replacement regions are
        // immune (they are bracketed by MapGuard sentinels, which NormalizeExceptMappedRegions
        // skips and strips).
        if (outputDecl?.NormalizationForm != null)
        {
            System.Text.NormalizationForm? form = outputDecl.NormalizationForm.ToUpperInvariant() switch
            {
                "NFC" => System.Text.NormalizationForm.FormC,
                "NFD" => System.Text.NormalizationForm.FormD,
                "NFKC" => System.Text.NormalizationForm.FormKC,
                "NFKD" => System.Text.NormalizationForm.FormKD,
                _ => null
            };
            if (form.HasValue)
                output = NormalizeContentRegions(output, form.Value);
        }

        // Characters that cannot be represented in the target encoding are emitted as numeric
        // character references (W3C Serialization 4.0 §7.2), matching PhoenixmlDb.XQuery's
        // encoding-aware WriteTextEscaped/WriteCDataEncodingAware. This runs after character
        // maps and normalization so replacement text is included, and before the XML/DOCTYPE
        // prolog is prepended so the scan sees only the serialized element tree.
        if (outputDecl != null &&
            outputDecl.EffectiveMethod is OutputMethod.Xml or OutputMethod.Xhtml or OutputMethod.Html &&
            !string.IsNullOrEmpty(outputDecl.Encoding))
        {
            output = EscapeUnrepresentableCharacters(output, outputDecl.Encoding);
        }

        return output;
    }

    /// <summary>What goes before the result: the XML declaration, the DOCTYPE, the byte-order mark.</summary>
    internal static string ApplyProlog(string output, FinalizePlan plan)
    {
        var outputDecl = plan.Decl;
        var foreignXhtmlRoot = plan.ForeignXhtmlRoot;
        // phx:indent-style="saxon-he-10" (xslt#499): the declaration and the DOCTYPE as Saxon-HE 10.9 lays them out.
        if (outputDecl is { IndentStyle: IndentStyle.SaxonHe10, EffectiveMethod: OutputMethod.Xml or OutputMethod.Xhtml }
            && (outputDecl.Indent ?? outputDecl.EffectiveMethod == OutputMethod.Xhtml)
            && !output.StartsWith("<?xml", StringComparison.Ordinal))
        {
            output = SaxonHe10Prolog(output, outputDecl);
        }
        // Emit XML declaration if requested
        else if (outputDecl != null &&
            (outputDecl.EffectiveMethod == OutputMethod.Xml || outputDecl.EffectiveMethod == OutputMethod.Xhtml) &&
            outputDecl.OmitXmlDeclaration != true &&
            !output.StartsWith("<?xml", StringComparison.Ordinal))
        {
            var encoding = outputDecl.Encoding ?? "UTF-8";
            var version = outputDecl.Version ?? "1.0";
            var decl = $"<?xml version=\"{version}\" encoding=\"{encoding}\"";
            if (outputDecl.Standalone.HasValue)
                decl += outputDecl.Standalone.Value ? " standalone=\"yes\"" : " standalone=\"no\"";
            decl += "?>";
            // Indented output starts the markup that follows on a line of its own, as Saxon writes
            // it; it followed the declaration on the same line. Text that follows it (output that
            // is not a well-formed document) is not changed: a newline there would be content
            // (W3C whitespace-022/023).
            var indented = outputDecl.Indent ?? (outputDecl.EffectiveMethod == OutputMethod.Xhtml);
            if (indented && output.Length > 0 && output[0] == '<')
                decl += "\n";
            output = decl + output;
        }

        // Emit DOCTYPE declaration if doctype-system (and optionally doctype-public) is set.
        // A zero-length doctype-system value is treated as if the parameter were absent, so no
        // DOCTYPE is emitted (Serialization erratum E31; XSLT tests output-0312/0313 use an empty
        // doctype-system to override an imported/named non-empty value back to "none").
        if (outputDecl != null && !string.IsNullOrEmpty(outputDecl.DoctypeSystem))
        {
            if (outputDecl.IndentStyle != IndentStyle.SaxonHe10 || !(outputDecl.Indent ?? outputDecl.EffectiveMethod == OutputMethod.Xhtml)
                || outputDecl.EffectiveMethod is not (OutputMethod.Xml or OutputMethod.Xhtml))
                output = InsertDoctype(output, outputDecl.DoctypePublic, outputDecl.DoctypeSystem);
        }
        // HTML5 DOCTYPE: html/xhtml output with html-version >= 5 emits "<!DOCTYPE name>" using the
        // document element's serialized (case-preserving) name (Serialization 3.0 HTML/XHTML output
        // methods; W3C bug 20264 ruling — a DOCTYPE is emitted even when only doctype-public is set).
        // Skipped for a foreign-namespace XHTML root, which serializes by XML rules.
        else if (outputDecl != null && !foreignXhtmlRoot &&
                 outputDecl.EffectiveMethod is OutputMethod.Html or OutputMethod.Xhtml &&
                 Html5DoctypeApplies(outputDecl))
        {
            // The saxon-he-10 layout writes the document element right after it, as Saxon-HE 10.9
            // does; otherwise it is on a line of its own.
            var saxonLayout = outputDecl is { IndentStyle: IndentStyle.SaxonHe10, EffectiveMethod: OutputMethod.Xml or OutputMethod.Xhtml }
                && (outputDecl.Indent ?? outputDecl.EffectiveMethod == OutputMethod.Xhtml);
            output = InsertHtml5Doctype(output, newline: !saxonLayout);
        }

        // Prepend UTF-8 BOM when byte-order-mark="yes"
        if (outputDecl?.ByteOrderMark == true)
        {
            output = "\uFEFF" + output;
        }

        return output;
    }

    /// <summary>The last steps: URI attributes of html and xhtml, the text sentinels, and the html method's raw-text elements.</summary>
    internal static string ApplyFinalSteps(string output, FinalizePlan plan)
    {
        var outputDecl = plan.Decl;
        // escape-uri-attributes: in HTML/XHTML output, percent-encode non-ASCII characters
        // in URI-valued attributes (href, src, action, cite, data, formaction, poster, srcset, usemap)
        // when "yes" (the default). Even when "no", a URI-valued attribute still requires a literal
        // double quote to be emitted as a numeric character reference (&#34;) rather than the named
        // entity &quot; (output-0103c); the pass runs unconditionally for HTML/XHTML and the
        // percent-encoding half is gated on escape-uri-attributes.
        if (outputDecl != null &&
            (outputDecl.EffectiveMethod == OutputMethod.Html || outputDecl.EffectiveMethod == OutputMethod.Xhtml))
        {
            output = EscapeUriAttributes(output, percentEncode: outputDecl.EscapeUriAttributes != false);
        }

        // undeclare-prefixes="yes" only has effect for XML 1.1 output. Since this engine
        // produces XML 1.0 output, namespace undeclarations (xmlns:prefix="") are not
        // generated. This is correct per the serialization spec: undeclare-prefixes is a
        // no-op for XML 1.0 because namespace undeclarations are not permitted in XML 1.0.

        // Restore sentinel-escaped text content from method="text" result-documents.
        // Sentinels protect text node content (from xsl:sequence/xsl:value-of/xsl:text)
        // from StripXmlMarkup which only strips generated XML markup.
        if (output.Contains('\uFDD0', StringComparison.Ordinal))
        {
            output = output
                .Replace("\uFDD0", "<", StringComparison.Ordinal)
                .Replace("\uFDD1", ">", StringComparison.Ordinal)
                .Replace("\uFDD2", "&", StringComparison.Ordinal);
        }

        // HTML output method: script and style are CDATA (raw-text) elements \u2014 their content is
        // serialized verbatim with no XML escaping (Serialization 3.0, HTML output; output-0154/
        // 0159). The element tree is escaped as normal XML up to this point so every preceding
        // tag-scanning step (the result writer: html forms, Content-Type meta, indentation;
        // EscapeUriAttributes) sees well-formed markup; only now, as the final step, is the
        // XML-escaping of script/style *content* reversed so <, >, & appear literally.
        if (outputDecl?.EffectiveMethod == OutputMethod.Html)
        {
            output = DefaultXsltExecutionContext.UnescapeHtmlRawTextElements(output);
        }

        return output;
    }
    /// <summary>
    /// Transforms with "raw" delivery: returns the raw XDM result value(s) instead of
    /// serialized output. Used by fn:transform with delivery-format='raw'.
    /// Function items, maps, and atomic values are preserved as-is.
    /// </summary>
    internal Task<object?> TransformRawAsync(XdmNode source, XsltTransformOptions? options, XdmInMemoryStore? nodeStore)
        => RunInImplicitTimezone(options, () => TransformRawOnCurrentStackAsync(source, options, nodeStore));

    private async Task<object?> TransformRawOnCurrentStackAsync(XdmNode source, XsltTransformOptions? options, XdmInMemoryStore? nodeStore)
    {
        EnsureStrictStreamability(options);
        ArgumentNullException.ThrowIfNull(source);
        options ??= new XsltTransformOptions();

        var outputBuilder = new StringBuilder();
        var context = new DefaultXsltExecutionContext(
            _stylesheet,
            _templateIndex,
            source,
            outputBuilder,
            options,
            nodeStore,
            _schemaProvider);
        context.Owner = this;

        // With no source document the focus for global variables is the supplied global context
        // item when there is one, and absent otherwise. Pushing AbsentFocus unconditionally made
        // a stylesheet with xsl:global-context-item use="required" fail on any global reading "."
        // even though fn:transform had been given the item.
        EnforceGlobalContextItem(options);

        var globalFocus = ResolveGlobalContextItem(options, nodeStore, context);
        if (!options.HasSourceDocument)
            context.PushContextItem(
                globalFocus ?? PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus,
                globalFocus != null ? 1 : 0,
                globalFocus != null ? 1 : 0);

        await InitializeGlobalsInDependencyOrderAsync(context, outputBuilder).ConfigureAwait(false);

        if (!options.HasSourceDocument)
            context.PopContextItem();

        BindExternalParameters(context, options);

        // Enable sequence collection to capture raw XDM values (function items, maps, etc.)
        // Ordered, so that markup written between the items is kept (EndRawSequenceCollection).
        context.BeginOrderedSequenceCollection();

        if (options.InitialFunction != null)
        {
            var funcName = options.InitialFunction.Value;
            var arity = options.InitialFunctionArguments.Count;
            var funcKey = (funcName, arity);
            if (!_stylesheet.Functions.TryGetValue(funcKey, out var func))
                throw new XsltException($"XTDE0041: No public stylesheet function '{funcName.LocalName}' with arity {arity}");
            // XTDE0041 has TWO halves - the function must exist AND be public - and this path
            // only had the first. TransformAsync (~line 318) carries both. Missing the
            // visibility half meant fn:transform happily invoked a PRIVATE package function
            // and returned its value, so a caller testing that private functions are
            // unreachable got a result instead of an error.
            if (!IsInvocableAsInitialFunction(func))
                throw new XsltException(
                    $"XTDE0041: Stylesheet function '{funcName.LocalName}' is not public");
            // Translate XdmNode arguments into this engine's node store so XPath/xsl:evaluate
            // inside the function can navigate them (string-value, child axes, etc.).
            // Without this, a node passed across fn:transform's engine boundary reaches
            // the function as an opaque reference — name() works but string() returns ""
            // because the inner store can't resolve the foreign Children NodeIds
            // (Martin Honnen 2026-05-18, fn:transform with initial-function +
            // xsl:evaluate context-item passing a node from the outer engine).
            IReadOnlyList<object?> translatedArgs = TranslateNodeArgumentsToLocalStore(
                options.InitialFunctionArguments, context);
            var result = await context.CallXsltFunctionAsync(func, translatedArgs).ConfigureAwait(false);
            // Always preserve the raw function result through RawResult so callers can
            // surface the typed XDM value (xs:boolean, map, function, etc.) instead of
            // the text-serialized form (Martin Honnen 2026-05-18: fn:transform with
            // delivery-format='raw' and an XSLT-internal initial-function call was
            // returning the string "false" where the function returned xs:boolean true).
            options.RawResult.Value = WrapNodesForCrossStoreTransport(result, context);
            if (!options.ReturnRawXdm)
                context.SerializeFunctionResult(result, outputBuilder);
        }
        else if (options.InitialTemplate != null || (!options.HasSourceDocument && NoInitialMatchSelection(options) && _stylesheet.NamedTemplates.Keys.Any(IsDefaultInitialTemplate)))
        {
            var initialTemplate = options.InitialTemplate
                ?? _stylesheet.NamedTemplates.Keys.First(IsDefaultInitialTemplate);
            // XTDE0040: Check that initial template is public (in packages)
            // In TransformRawAsync (used by fn:transform), check all templates since
            // fn:transform targets specific packages — xsl:expose visibility is enforced.
            if (context.FindNamedTemplate(initialTemplate) is null)
                throw InitialTemplateNotFound(initialTemplate);
            if (_stylesheet.IsPackage
                && _stylesheet.NamedTemplates.TryGetValue(initialTemplate, out var rawTmpl)
                && !IsEntryPointVisible(rawTmpl))
                throw new XsltException($"XTDE0040: Initial template '{initialTemplate.LocalName}' is not public");
            if (!options.HasSourceDocument)
                context.PushContextItem(
                    context.ImportEntryValue(options.InitialContextItem) ?? PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus,
                    options.InitialContextItem != null ? 1 : 0,
                    options.InitialContextItem != null ? 1 : 0);
            await context.CallTemplateAsync(initialTemplate, BuildInitialTemplateWithParams(options)).ConfigureAwait(false);
            if (!options.HasSourceDocument)
                context.PopContextItem();
        }
        else if (options.InitialModeSelect != null || options.InitialModeSelectValue != null)
        {
            var selectExpr = BuildInitialModeSelectExpression(context, options);
            RequireEligibleInitialMode(options.InitialMode);
            var effectiveInitialMode = EffectiveInitialMode(options.InitialMode);
            await context.ApplyTemplatesAsync(
                selectExpr, effectiveInitialMode, [], BuildInitialTemplateWithParams(options)).ConfigureAwait(false);
        }
        else
        {
            RequireEligibleInitialMode(options.InitialMode);
            var effectiveInitialMode = EffectiveInitialMode(options.InitialMode);
            await context.ApplyTemplatesAsync(
                ContextItemExpression.Instance,
                effectiveInitialMode, [], BuildInitialTemplateWithParams(options)).ConfigureAwait(false);
        }

        var rawItems = context.EndRawSequenceCollection();
        SecondaryResultDocuments = context.SecondaryResults;

        // If sequence items were collected, return them. Wrap any node items so they
        // survive the trip out of the inner store (caller re-anchors).
        if (rawItems.Count > 0)
        {
            object? raw = rawItems.Count == 1 ? rawItems[0] : rawItems.ToArray();
            return WrapNodesForCrossStoreTransport(raw, context);
        }

        // InitialFunction returned a single raw XDM value (booleans, maps, function items,
        // arrays, etc.) — surface it directly so type identity isn't lost to text
        // serialization. The InitialFunction branch sets RawResult unconditionally
        // (already wrapped above when set).
        if (options.InitialFunction != null && options.RawResult.Value != null)
            return options.RawResult.Value;

        // Fallback: if no sequence items but text was generated, return the text
        var text = outputBuilder.ToString();
        return !string.IsNullOrEmpty(text) ? new SerializedMarkup(text) : null;
    }

    /// <summary>
    /// The serialized result tree of a raw transformation whose templates constructed nodes, so
    /// that there was no typed value to return. The caller parses it back into nodes.
    /// </summary>
    /// <remarks>
    /// It used to be returned as a bare string, which a caller could not tell from a typed
    /// xs:string result. Callers guessed by looking for '&lt;', so a string VALUE that held
    /// markup — the text of an XML file read with unparsed-text() — was parsed into nodes and
    /// came back as several items (xslt#314).
    /// </remarks>
    internal sealed record SerializedMarkup(string Text);

    /// <summary>
    /// Wrapper for an XdmNode argument crossing fn:transform's engine boundary.
    /// The outer engine serializes the node to XML; the inner engine re-parses
    /// into its own node store so XPath/xsl:evaluate inside the called function
    /// can navigate children, compute string-value, etc.
    /// </summary>
    /// <summary>
    /// A node ferried out of the inner engine's store, as the serialized ROOT of its tree plus
    /// the child-index path from that root down to the node itself.
    /// </summary>
    /// <remarks>
    /// It used to carry the node's OWN serialization, which discards everything above it: a
    /// &lt;book&gt; came back as the root of a fresh one-element document, so fn:path() reported
    /// /Q{}book[1] for every result rather than /Q{}books[1]/Q{}book[1] and [2]. Reported by
    /// Martin Honnen via sxq, an XQuery Schematron implementation, calling fn:transform with
    /// delivery-format='raw'. Ancestors cannot survive a round-trip that never carried them.
    ///
    /// <see cref="ChildPath"/> is a chain of child indices, not an XPath: indices need no
    /// namespace context at the far end and cannot be ambiguous.
    /// </remarks>
    internal sealed record CrossStoreNodeRef(string Xml, bool IsElement, int[]? ChildPath = null, string? DocumentUri = null,
        bool External = false)
    {
        /// <summary>The root of the serialized tree is an element (no document node over it).</summary>
        public bool RootIsElement { get; init; }

        /// <summary>
        /// The root node in the inner store: two results of one tree share it, and two trees that
        /// serialize alike do not.
        /// </summary>
        public object? Root { get; init; }

        /// <summary>The node itself in the inner store: a caller that owns it keeps it as it is.</summary>
        public Xdm.Nodes.XdmNode? Node { get; init; }
    }

    /// <summary>
    /// Returns a copy of <paramref name="args"/> with any <see cref="CrossStoreNodeRef"/>
    /// arguments re-parsed into the run store of <paramref name="context"/>, and any node of
    /// another store given as the run's own copy (EntryNodeImport). Other arguments pass
    /// through unchanged.
    /// </summary>
#pragma warning disable CA1859
    private static List<object?> TranslateNodeArgumentsToLocalStore(
        IReadOnlyList<object?> args, DefaultXsltExecutionContext context)
#pragma warning restore CA1859
    {
        var store = context._nodeStore;
        if (store == null || args.Count == 0)
            return args is List<object?> list ? list : new List<object?>(args);
        // Recurse via UnwrapCrossStoreValue rather than testing only the top level: an argument
        // may be a SEQUENCE of nodes, which arrives as an array of wrappers. Unwrapping only a
        // bare CrossStoreNodeRef left those arrays untouched, so a single-node argument worked
        // while a two-node one came through empty.
        var translated = new List<object?>(args.Count);
        var anyChanged = false;
        foreach (var arg in args)
        {
            // A node of another store is read as the run's own copy (EntryNodeImport).
            var one = context.ImportEntryValue(UnwrapCrossStoreValue(arg, store));
            if (!ReferenceEquals(one, arg)) anyChanged = true;
            translated.Add(one);
        }
        if (!anyChanged) return args is List<object?> list ? list : new List<object?>(args);
        return translated;
    }

    /// <summary>Child node ids of an element or document; empty for anything else.</summary>
    private static IReadOnlyList<NodeId> ChildIdsOf(Xdm.Nodes.XdmNode node) => node switch
    {
        Xdm.Nodes.XdmElement e => e.Children,
        Xdm.Nodes.XdmDocument d => d.Children,
        _ => System.Array.Empty<NodeId>(),
    };

    /// <summary>
    /// Whether a named template of the principal package can be its initial template: public or
    /// final there. A template from a used package is private in the using package unless an
    /// xsl:accept rule says otherwise, so its own visibility attribute is not the answer (W3C
    /// accept-913: the used package's public xsl:initial-template, never accepted, is XTDE0040).
    /// </summary>
    private static bool IsEntryPointVisible(XsltTemplate template)
    {
        if (template.VisibilityAttr is not ("public" or "final"))
            return false;
        return template.PackageStylesheet is null || template.DeclaredInOverride || template.VisibilityFromAccept;
    }

    /// <summary>
    /// XTDE0040 for an initial template that does not exist. All three entry points (Transform,
    /// TransformRaw and the sequence variant) checked that an initial template was PUBLIC and
    /// none checked that it EXISTED, so a missing one fell through to xsl:call-template's
    /// lookup and surfaced as that instruction's error instead of the invocation's.
    /// </summary>
    private static XsltException InitialTemplateNotFound(QName name)
        => new($"XTDE0040: Initial template '{name.LocalName}' does not exist in the stylesheet");

    /// <summary>
    /// Wraps any <see cref="Xdm.Nodes.XdmElement"/> / <see cref="Xdm.Nodes.XdmDocument"/>
    /// items in <paramref name="value"/> as <see cref="CrossStoreNodeRef"/>s, serialized
    /// via <paramref name="context"/> so the inner engine's store can be walked while it
    /// is still live. The caller (e.g. <c>XsltTransformProvider</c>) re-anchors into its
    /// own store before handing the result back to the user.
    ///
    /// Without this wrap, raw-delivery node results carry Children/Parent NodeIds from
    /// the now-dying inner store: outer-side serialization yields stripped subtrees
    /// (Martin Honnen: <c>&lt;root/&gt;</c> instead of <c>&lt;root&gt;text&lt;/root&gt;</c>),
    /// and <c>path()</c> walks the wrong ancestor chain when Parent NodeIds collide with
    /// unrelated nodes in the outer store.
    /// </summary>
    internal static object? WrapNodesForCrossStoreTransport(object? value, DefaultXsltExecutionContext context)
    {
        if (value is null) return null;
        // A node of the copy the run was given of a caller's tree (a start node, the global context
        // item, a parameter) is the caller's own node, of any kind: it goes back as that node.
        if (value is Xdm.Nodes.XdmNode entry && context.OriginalOfEntryCopy(entry) is { } original)
            return original;
        if (value is Xdm.Nodes.XdmElement or Xdm.Nodes.XdmDocument)
            return WrapNode((Xdm.Nodes.XdmNode)value, context);
        if (value is object?[] arr)
        {
            var wrapped = new object?[arr.Length];
            for (var i = 0; i < arr.Length; i++)
                wrapped[i] = WrapNodesForCrossStoreTransport(arr[i], context);
            return wrapped;
        }
        return value;
    }

    /// <summary>
    /// One element or document node of the run as a <see cref="CrossStoreNodeRef"/>: the serialized
    /// root of its tree, the path to it, the root itself and the node itself.
    /// </summary>
    private static CrossStoreNodeRef WrapNode(Xdm.Nodes.XdmNode node, DefaultXsltExecutionContext context)
    {
        {
            // Climb to the root, recording which child we came up through at each step, then
            // serialize the ROOT. Serializing the node alone is what stripped its ancestors.
            var path = new List<int>();
            var current = node;
            while (current.Parent is { } parentId
                   && context._nodeStore?.GetNode(parentId) is Xdm.Nodes.XdmNode parent)
            {
                var kids = ChildIdsOf(parent);
                var idx = -1;
                for (var k = 0; k < kids.Count; k++)
                {
                    if (kids[k] == current.Id) { idx = k; break; }
                }
                if (idx < 0) break;   // detached mid-climb; keep what we have
                path.Insert(0, idx);
                current = parent;
            }
            var xml = context.SerializeXdmNodeToXml(current);
            return new CrossStoreNodeRef(xml, IsElement: node is Xdm.Nodes.XdmElement,
                ChildPath: path.Count > 0 ? path.ToArray() : null)
            {
                RootIsElement = current is Xdm.Nodes.XdmElement,
                Root = current,
                Node = node,
            };
        }
    }

    /// <summary>
    /// Enforces xsl:global-context-item (XSLT 3.0 §3.7.2): a stylesheet declaring
    /// <c>use="required"</c> must be given a global context item, and one declaring
    /// <c>use="absent"</c> must not be.
    /// </summary>
    /// <remarks>
    /// Shared by every entry point. Two of them — the fn:transform paths — had no check at all,
    /// so a stylesheet that required a global context item and was given none ran on to fail as
    /// XPDY0002 when a global variable evaluated ".", reporting the downstream symptom instead
    /// of the spec-defined error for exactly this condition. The other two were also incomplete:
    /// they tested only for a source document, so an item supplied through fn:transform's
    /// global-context-item option did not count as satisfying "required" and, conversely, could
    /// be handed to a stylesheet declaring "absent" without complaint.
    /// </remarks>
    private void EnforceGlobalContextItem(XsltTransformOptions options)
    {
        // A streamed source is not the global context item (XSLT 3.0 §2.3.2): only a separate item counts.
        var supplied = options.GlobalContextItem != null || (options.HasSourceDocument && !options.SourceIsStreamed);
        if (_stylesheet.GlobalContextItemUse == Ast.ContextItemUse.Required && !supplied)
            throw new XsltException(options.SourceIsStreamed
                ? "XTDE3086: The stylesheet requires a global context item (xsl:global-context-item use=\"required\"), "
                    + "but the source is streamed, so it cannot be the global context item. Supply a separate global context "
                    + "item with --global-context-item (XsltTransformer.SetGlobalContextItem), or read the source into memory "
                    + "with --no-stream (DisableStreaming)."
                : "XTDE3086: The stylesheet requires a global context item (use=\"required\"), but none was supplied");
        if (_stylesheet.GlobalContextItemUse == Ast.ContextItemUse.Absent && supplied)
            throw new XsltException("XTSE3088: The stylesheet specifies that no global context item should be supplied (use=\"absent\"), but a global context item was provided");
    }

    /// <summary>
    /// The global context item to use as the focus while global variables are evaluated,
    /// re-anchoring a cross-store node into <paramref name="store"/> first. A node of another
    /// store is read as the run's own copy (EntryNodeImport).
    /// </summary>
    private static object? ResolveGlobalContextItem(XsltTransformOptions options, XdmInMemoryStore? store,
        DefaultXsltExecutionContext context)
        => context.ImportEntryValue(UnwrapCrossStoreValue(options.GlobalContextItem, store));

    /// <summary>
    /// Whether a function can be the initial function: its visibility is public or final (XTDE0041).
    /// A function with no visibility attribute is private, in a stylesheet as in a package (§3.5.3.1,
    /// "Otherwise, private"); Saxon-HE 12.10 also refuses it. The engine reads an unstated
    /// visibility as public elsewhere, so that xsl:evaluate can call ordinary stylesheet
    /// functions, and that let a private function be the initial function (W3C
    /// initial-function-905). A function from a used package has its visibility in this package.
    /// </summary>
    private static bool IsInvocableAsInitialFunction(Ast.XsltFunction func)
    {
        var visibility = func.PackageStylesheet is not null
            ? func.VisibilityInUsingPackage ?? func.Visibility
            : func.VisibilityStated || func.VisibilityAttr is not null ? func.Visibility : Ast.Visibility.Private;
        return visibility is Ast.Visibility.Public or Ast.Visibility.Final;
    }

    /// <summary>
    /// Re-anchors any <see cref="CrossStoreNodeRef"/> in a parameter value into
    /// <paramref name="store"/>, recursing through sequences. Values carrying no wrapper pass
    /// through untouched.
    /// </summary>

    internal static object? UnwrapCrossStoreValue(object? value, XdmInMemoryStore? store)
    {
        if (store == null) return value;
        switch (value)
        {
            case CrossStoreNodeRef wrapped:
                return ReparseCrossStoreNode(wrapped, store);
            // A LINQ to XML or System.Xml node handed to SetParameter (xslt#12). It reached XPath as a foreign .NET
            // object, so $p instance of node() was false and every axis step failed ("context item is not a node").
            case System.Xml.Linq.XNode xnode:
                return ReparseXml(xnode.ToString(System.Xml.Linq.SaveOptions.DisableFormatting),
                    isElement: xnode is System.Xml.Linq.XElement, store);
            case XmlNode xmlNode:
                return ReparseXml(xmlNode.OuterXml, isElement: xmlNode is XmlElement, store);
            case object?[] items:
            {
                object?[]? rebuilt = null;
                for (var i = 0; i < items.Length; i++)
                {
                    var one = UnwrapCrossStoreValue(items[i], store);
                    if (!ReferenceEquals(one, items[i]))
                        (rebuilt ??= (object?[])items.Clone())[i] = one;
                }
                return rebuilt ?? items;
            }
            default:
                return value;
        }
    }

    private static object? ReparseCrossStoreNode(CrossStoreNodeRef wrapped, XdmInMemoryStore store)
        => ReparseXml(wrapped.Xml, wrapped.IsElement, store, wrapped.DocumentUri, wrapped.External);

    /// <summary>
    /// Parses serialized node markup into <paramref name="store"/>: a document node, or its element when
    /// <paramref name="isElement"/> — the shape the caller supplied.
    /// </summary>
    private static object? ReparseXml(string? xml, bool isElement, XdmInMemoryStore store, string? documentUri = null,
        bool external = false)
    {
        if (string.IsNullOrEmpty(xml)) return null;
        try
        {
            // A document from outside is read as the principal source is (xslt#627).
            XmlDocument doc;
            if (external)
                doc = LoadExternalXml(xml);
            else
            {
                doc = new XmlDocument { PreserveWhitespace = true };
                doc.LoadXml(xml);
            }
            var localDoc = ConvertToXdm(doc, store, documentUri);
            if (isElement && localDoc.DocumentElement.HasValue)
            {
                var rootId = localDoc.DocumentElement.Value;
                return (object?)(store.GetNode(rootId) as Xdm.Nodes.XdmElement) ?? localDoc;
            }
            return localDoc;
        }
        catch (XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// Transforms a string XML source with raw delivery.
    /// </summary>
    /// <summary>
    /// Raw transform whose initial context item is an arbitrary XDM item — typically
    /// a map or array produced by a previous transform's <c>parse-json</c> call,
    /// chained back in via <see cref="XsltTransformer.TransformToSequenceAsync"/>.
    /// The XSLT data model allows the context item to be any item, but the engine
    /// surface previously required a source node, which silently lost non-node
    /// inputs (Martin Honnen 2026-05-21 JSON-chaining repro: lookup on
    /// XdmDocument because the map was replaced with a synthetic <c>&lt;empty/&gt;</c>).
    /// </summary>
    internal Task<object?> TransformRawWithInitialContextItemAsync(
        object initialContextItem,
        XsltTransformOptions? options,
        XdmInMemoryStore nodeStore)
        => RunInImplicitTimezone(options, () => TransformRawWithInitialContextItemOnCurrentStackAsync(initialContextItem, options, nodeStore));

    private async Task<object?> TransformRawWithInitialContextItemOnCurrentStackAsync(
        object initialContextItem,
        XsltTransformOptions? options,
        XdmInMemoryStore nodeStore)
    {
        EnsureStrictStreamability(options);
        ArgumentNullException.ThrowIfNull(initialContextItem);
        ArgumentNullException.ThrowIfNull(nodeStore);
        options ??= new XsltTransformOptions();

        // Synthetic empty XdmDocument satisfies the executor's constructor (it always
        // wants *some* node to seed the context stack); the real focus is pushed below.
        var syntheticDocId = nodeStore.NextId();
        var syntheticDoc = new XdmDocument
        {
            StringValueResolver = nodeStore.StringValueResolver,
            Id = syntheticDocId,
            Document = new DocumentId(0),
            Children = [],
            BaseUri = options.SourceDocumentUri?.AbsoluteUri
        };
        nodeStore.Register(syntheticDoc);

        var outputBuilder = new StringBuilder();
        var context = new DefaultXsltExecutionContext(
            _stylesheet,
            _templateIndex,
            syntheticDoc,
            outputBuilder,
            options,
            nodeStore,
            _schemaProvider);
        context.Owner = this;

        // Globals see the global context item when one was supplied, absent otherwise — the
        // same rule as the no-source path above. A global variable declared select="." is
        // evaluated here, long before the initial focus below is established.
        EnforceGlobalContextItem(options);

        var globalFocus = ResolveGlobalContextItem(options, nodeStore, context);
        context.PushContextItem(
            globalFocus ?? PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus,
            globalFocus != null ? 1 : 0,
            globalFocus != null ? 1 : 0);
        await InitializeGlobalsInDependencyOrderAsync(context, outputBuilder).ConfigureAwait(false);
        context.PopContextItem();

        BindExternalParameters(context, options);

        // Replace the constructor's synthetic-doc focus with the caller's actual item.
        // PopContextItem first drops the synthetic doc that the constructor seeded.
        context.PopContextItem();
        context.PushContextItem(context.ImportEntryValue(initialContextItem)!, 1, 1);

        // A raw result keeps the markup written between its items (EndRawSequenceCollection).
        if (options.ReturnRawXdm)
            context.BeginOrderedSequenceCollection();
        else
            context.BeginSequenceCollection();
        try
        {
            if (options.InitialTemplate != null
                || (!options.HasSourceDocument && NoInitialMatchSelection(options) && _stylesheet.NamedTemplates.Keys.Any(IsDefaultInitialTemplate)))
            {
                var initialTemplate = options.InitialTemplate
                    ?? _stylesheet.NamedTemplates.Keys.First(IsDefaultInitialTemplate);
                if (context.FindNamedTemplate(initialTemplate) is null)
                    throw InitialTemplateNotFound(initialTemplate);
                if (_stylesheet.IsPackage
                    && _stylesheet.NamedTemplates.TryGetValue(initialTemplate, out var rawTmpl)
                    && rawTmpl.VisibilityAttr is not ("public" or "final"))
                    throw new XsltException($"XTDE0040: Initial template '{initialTemplate.LocalName}' is not public");
                await context.CallTemplateAsync(initialTemplate, BuildInitialTemplateWithParams(options)).ConfigureAwait(false);
            }
            else
            {
                RequireEligibleInitialMode(options.InitialMode);
                var effectiveInitialMode = EffectiveInitialMode(options.InitialMode);
                // ContextItemExpression.Instance evaluates to '.' — the supplied item.
                await context.ApplyTemplatesAsync(
                    ContextItemExpression.Instance,
                    effectiveInitialMode, [], BuildInitialTemplateWithParams(options)).ConfigureAwait(false);
            }
        }
        finally
        {
            context.PopContextItem();
        }

        var rawItems = options.ReturnRawXdm ? context.EndRawSequenceCollection() : context.EndSequenceCollection();
        SecondaryResultDocuments = context.SecondaryResults;

        if (rawItems.Count > 0)
        {
            // When the caller wants a serialized string (TransformAsync, i.e. not the
            // raw-XDM chaining path used by TransformToSequenceAsync) and the principal
            // output is a JSON-family method, serialize the collected map / array / atomic
            // items as JSON rather than returning them raw — otherwise the string facade
            // ToString()s the result into a CLR type name like
            // "PhoenixmlDb.XQuery.Execution.OrderedXdmMap" (Martin Honnen 2026-06-14,
            // JSON input fed through TransformAsync(XdmSequence)).
            if (!options.ReturnRawXdm)
            {
                var jsonOutDecl = context.PrimaryOutputMatchedDeclaration ?? _stylesheet.PrincipalOutput;
                if (jsonOutDecl?.EffectiveMethod is OutputMethod.Json or OutputMethod.Adaptive or OutputMethod.Csv)
                {
                    var jsonBuilder = new StringBuilder();
                    AppendJsonItems(rawItems, jsonBuilder, jsonOutDecl, nodeStore,
                        JsonKeepsSolidus(jsonOutDecl, context.PrincipalOutputCharacterMaps));
                    var jsonOut = jsonBuilder.ToString();
                    // Route JSON-family output through full finalization so character-maps /
                    // normalization / sentinel restore apply. FinalizeOutput only runs the
                    // indentation step for XML/HTML/XHTML methods, so already-emitted JSON is
                    // not re-indented or corrupted.
                    return FinalizeOutput(jsonOut, jsonOutDecl, context.PrincipalOutputCharacterMaps, FinalizeKind.Primary, context.AllowedOutputMethods);
                }
            }

            object? raw = rawItems.Count == 1 ? rawItems[0] : rawItems.ToArray();
            return WrapNodesForCrossStoreTransport(raw, context);
        }

        if (outputBuilder.Length == 0)
            return null;

        var serialized = outputBuilder.ToString();

        // The raw-XDM chaining caller (TransformToSequenceAsync, ReturnRawXdm) re-parses
        // this serialized markup back into a navigable node downstream, so it must receive
        // the bare markup — full finalization would prepend an XML declaration / DOCTYPE /
        // BOM that breaks that re-parse. Leave it raw, matching the rawItems branches above.
        if (options.ReturnRawXdm)
            return new SerializedMarkup(serialized);

        // Route serialized output through the same full finalization the main TransformAsync
        // path applies — otherwise serialized output produced from a non-node (e.g. JSON-map)
        // initial context item ignored xsl:output indent="yes", character maps, normalization,
        // etc. (Martin Honnen 2026-06-12).
        var rawOutputDecl = context.PrimaryOutputMatchedDeclaration ?? _stylesheet.PrincipalOutput;
        return FinalizeOutput(serialized, rawOutputDecl, context.PrincipalOutputCharacterMaps, FinalizeKind.Primary, context.AllowedOutputMethods);
    }

    internal Task<object?> TransformRawAsync(string xmlSource, XsltTransformOptions? options = null)
        => RunInImplicitTimezone(options, () => TransformRawOnCurrentStackAsync(xmlSource, options));

    private async Task<object?> TransformRawOnCurrentStackAsync(string xmlSource, XsltTransformOptions? options)
    {
        EnsureStrictStreamability(options);
        ArgumentNullException.ThrowIfNull(xmlSource);
        if (xmlSource.Length > 0 && xmlSource[0] == '\uFEFF')
            xmlSource = xmlSource[1..];

        var doc = LoadExternalXml(xmlSource);

        var nodeStore = new XdmInMemoryStore();
        XdmDocument xdmDoc;
        using (nodeStore.ParsedDocument()) // the principal source: a parsed document (xslt#542)
            xdmDoc = ValidatedSource(doc, nodeStore, options) ?? ConvertToXdm(doc, nodeStore);

        _templateIndex.ResolvePatternNamespaces(StylesheetParser.ResolveNamespaceUri);
        foreach (var keyDef in _stylesheet.Keys.Values)
        {
            TemplateIndex.ResolveNamespacesInPattern(keyDef.Match, StylesheetParser.ResolveNamespaceUri);
            if (keyDef.OtherDefinitions != null)
                foreach (var other in keyDef.OtherDefinitions)
                    TemplateIndex.ResolveNamespacesInPattern(other.Match, StylesheetParser.ResolveNamespaceUri);
        }
        foreach (var acc in _stylesheet.Accumulators.Values)
            foreach (var rule in acc.Rules)
                TemplateIndex.ResolveNamespacesInPattern(rule.Match, StylesheetParser.ResolveNamespaceUri);
        foreach (var decl in _stylesheet.StripSpace)
            decl.Test.ResolveNamespace(StylesheetParser.ResolveNamespaceUri);
        foreach (var decl in _stylesheet.PreserveSpace)
            decl.Test.ResolveNamespace(StylesheetParser.ResolveNamespaceUri);
        if (_stylesheet.StripSpace.Count > 0)
            StripWhitespaceNodes(xdmDoc, _stylesheet.StripSpace, _stylesheet.PreserveSpace, nodeStore);

        return await TransformRawAsync(xdmDoc, options, nodeStore).ConfigureAwait(false);
    }

    /// <summary>
    /// Serializes a single XDM item as JSON (for method="json") or adaptive output.
    /// </summary>
    /// <summary>
    /// Serializes XDM items as CSV (XSLT 4.0 output method="csv").
    /// Each array/sequence is a row; atomic values are cells.
    /// </summary>
    internal static string SerializeAsCsv(List<object?> items)
    {
        var sb = new System.Text.StringBuilder();
        foreach (var item in items)
        {
            if (item is List<object?> row)
            {
                for (var i = 0; i < row.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    AppendCsvField(sb, row[i]?.ToString() ?? "");
                }
                sb.Append('\n');
            }
            else if (item is object?[] arrRow)
            {
                for (var i = 0; i < arrRow.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    AppendCsvField(sb, arrRow[i]?.ToString() ?? "");
                }
                sb.Append('\n');
            }
            else
            {
                AppendCsvField(sb, item?.ToString() ?? "");
                sb.Append('\n');
            }
        }
        return sb.ToString();
    }

    private static void AppendCsvField(System.Text.StringBuilder sb, string value)
    {
        if (value.Contains(',', StringComparison.Ordinal) || value.Contains('"', StringComparison.Ordinal)
            || value.Contains('\n', StringComparison.Ordinal) || value.Contains('\r', StringComparison.Ordinal))
        {
            sb.Append('"');
            sb.Append(value.Replace("\"", "\"\"", StringComparison.Ordinal));
            sb.Append('"');
        }
        else
        {
            sb.Append(value);
        }
    }

    /// <summary>
    /// Drains the JSON sequence-collection accumulator on <paramref name="context"/> and
    /// serializes its items into <paramref name="outputBuilder"/> per the principal
    /// xsl:output declaration's method/indent/allow-duplicate-names settings. Used by
    /// both the non-streaming and streaming transform entry points so they share
    /// identical JSON/Adaptive/CSV emission — without this shared path, the streaming
    /// path fell through to <c>CreateMapAsync</c>'s no-accumulator branch which serialized
    /// in adaptive mode (unquoted strings, no indent). Reported by Martin Honnen.
    /// </summary>
    internal static void FinalizeJsonOutput(
        DefaultXsltExecutionContext context,
        StringBuilder outputBuilder,
        XsltOutput? principalOutput,
        XdmInMemoryStore? nodeStore,
        XsltTransformOptions options)
    {
        if (context.EndOrderedSequenceCollection() is { } ordered)
        {
            FinalizeAdaptiveOutput(context, ordered, outputBuilder, principalOutput, nodeStore, options);
            return;
        }
        var jsonItems = context.EndSequenceCollection();
        if (options.ReturnRawXdm)
        {
            object? rawValue = jsonItems.Count switch
            {
                0 => null,
                1 => jsonItems[0],
                _ => jsonItems.ToArray()
            };
            options.RawResult.Value = WrapNodesForCrossStoreTransport(rawValue, context);
        }
        var textContent = outputBuilder.ToString();
        outputBuilder.Clear();
        if (!string.IsNullOrEmpty(textContent) && jsonItems.Count == 0)
        {
            outputBuilder.Append(textContent);
            return;
        }
        if (jsonItems.Count == 0)
            return;

        AppendJsonItems(jsonItems, outputBuilder, principalOutput, nodeStore,
            context.Owner!.JsonKeepsSolidus(principalOutput, context.PrincipalOutputCharacterMaps));
    }

    /// <summary>
    /// The principal result of the adaptive method: the items in the order they were written,
    /// each serialized as Serialization 3.1 §10 says, as PhoenixmlDb.XQuery's serializer does
    /// (QT3 measures it). A node goes by the xml method, with an XML declaration unless
    /// omit-xml-declaration is yes; a string is quoted; a map is <c>map{...}</c>; the items are
    /// separated by the item-separator, a newline by default. The json item writer was used
    /// instead, and it wrote strings bare and maps as JSON objects (W3C character-map-026,
    /// output-0721).
    /// </summary>
    private static void FinalizeAdaptiveOutput(
        DefaultXsltExecutionContext context,
        List<object?> items,
        StringBuilder outputBuilder,
        XsltOutput? principalOutput,
        XdmInMemoryStore? nodeStore,
        XsltTransformOptions options)
    {
        items.RemoveAll(static item => item is null);
        if (options.ReturnRawXdm)
        {
            object? rawValue = items.Count switch
            {
                0 => null,
                1 => items[0],
                _ => items.ToArray()
            };
            options.RawResult.Value = WrapNodesForCrossStoreTransport(rawValue, context);
        }
        if (items.Count == 0)
            return;
        if (nodeStore is null)
        {
            AppendJsonItems(items, outputBuilder, principalOutput, nodeStore, keepSolidus: true);
            return;
        }
        var separator = principalOutput?.ItemSeparator;
        var serializer = new PhoenixmlDb.XQuery.XQueryResultSerializer(nodeStore, new PhoenixmlDb.XQuery.SerializationOptions
        {
            Method = PhoenixmlDb.XQuery.OutputMethod.Adaptive,
            MethodDeclared = true,
            AdaptiveQuoteStrings = true,
            OmitXmlDeclaration = true,
            Indent = principalOutput?.Indent == true,
        });
        // Each node is serialized by the xml method on its own, so each has its own XML
        // declaration (Saxon writes one before every node but an attribute; output-0721). The
        // XQuery serializer writes one only for a document node, so it is written here.
        // A node inside an array or map does not get one.
        var declaration = principalOutput?.OmitXmlDeclaration == true
            ? null
            : $"<?xml version=\"{principalOutput?.Version ?? "1.0"}\" encoding=\"{principalOutput?.Encoding ?? "UTF-8"}\"?>";
        for (var i = 0; i < items.Count; i++)
        {
            if (i > 0)
                outputBuilder.Append(separator is null or "#absent" ? "\n" : separator);
            if (declaration is not null && items[i] is XdmNode and not (XdmAttribute or XdmNamespace))
                outputBuilder.Append(declaration);
            outputBuilder.Append(serializer.Serialize(items[i]));
        }
    }

    /// <summary>
    /// <see cref="FinalizeJsonOutput"/> for the streaming pass, which also writes the result to
    /// <paramref name="outputSink"/> when the caller gave one. The JSON is serialized after the
    /// last drain, so with a sink it stayed in the buffer and the caller got no output at all
    /// (W3C si-fork-815, once the TextReader overloads streamed).
    /// </summary>
    private static async Task FinalizeJsonOutputAsync(
        DefaultXsltExecutionContext context,
        StringBuilder outputBuilder,
        TextWriter? outputSink,
        XsltOutput? principalOutput,
        XdmInMemoryStore? nodeStore,
        XsltTransformOptions options)
    {
        FinalizeJsonOutput(context, outputBuilder, principalOutput, nodeStore, options);
        if (outputSink is null || outputBuilder.Length == 0)
            return;
        await outputSink.WriteAsync(outputBuilder.ToString()).ConfigureAwait(false);
        outputBuilder.Clear();
    }

    /// <summary>
    /// Serializes a non-empty list of JSON-family items (map / array / atomic) into
    /// <paramref name="outputBuilder"/> per the principal output's method, indent, and
    /// allow-duplicate-names settings. Shared by <see cref="FinalizeJsonOutput"/> and the
    /// initial-context-item transform path so both emit identical JSON / Adaptive / CSV.
    /// </summary>
    internal static void AppendJsonItems(
        List<object?> jsonItems,
        StringBuilder outputBuilder,
        XsltOutput? principalOutput,
        XdmInMemoryStore? nodeStore,
        bool keepSolidus = false)
        => WithJsonSolidus(keepSolidus, () =>
        {
            AppendJsonItemsCore(jsonItems, outputBuilder, principalOutput, nodeStore);
            return 0;
        });

    private static void AppendJsonItemsCore(
        List<object?> jsonItems,
        StringBuilder outputBuilder,
        XsltOutput? principalOutput,
        XdmInMemoryStore? nodeStore)
    {
        var effectiveMethod = principalOutput?.EffectiveMethod ?? OutputMethod.Json;
        if (effectiveMethod == OutputMethod.Csv)
        {
            outputBuilder.Append(SerializeAsCsv(jsonItems));
            return;
        }

        var allowDupNames = principalOutput?.AllowDuplicateNames == true;
        var jsonNodeMethod = principalOutput?.JsonNodeOutputMethod;
        var jsonIndent = effectiveMethod == OutputMethod.Json
            && (principalOutput?.Indent == true);
        if (jsonItems.Count == 1)
        {
            outputBuilder.Append(SerializeItemAsJson(jsonItems[0], effectiveMethod == OutputMethod.Adaptive, allowDupNames, nodeStore, jsonNodeMethod, jsonIndent));
            return;
        }
        if (effectiveMethod == OutputMethod.Adaptive)
        {
            for (int i = 0; i < jsonItems.Count; i++)
            {
                if (i > 0) outputBuilder.Append('\n');
                outputBuilder.Append(SerializeItemAsJson(jsonItems[i], true, allowDupNames, nodeStore, jsonNodeMethod));
            }
            return;
        }
        outputBuilder.Append('[');
        for (int i = 0; i < jsonItems.Count; i++)
        {
            if (i > 0) outputBuilder.Append(',');
            if (jsonIndent) { outputBuilder.Append('\n'); outputBuilder.Append("  "); }
            outputBuilder.Append(SerializeItemAsJson(jsonItems[i], false, allowDupNames, nodeStore, jsonNodeMethod, jsonIndent, 1));
        }
        if (jsonIndent && jsonItems.Count > 0) outputBuilder.Append('\n');
        outputBuilder.Append(']');
    }

    /// <summary>
    /// Appends a JSON newline followed by <paramref name="depth"/> levels of two-space
    /// indentation. Single-sourced so the JSON output method (<see cref="SerializeItemAsJson"/>)
    /// and the xml-to-json emitter (<c>XsltXmlToJsonFunction.SerializeJsonElement</c>) produce
    /// byte-identical indented layouts.
    /// </summary>
    internal static void AppendJsonNewlineIndent(StringBuilder sb, int depth)
    {
        sb.Append('\n');
        sb.Append(' ', depth * 2);
    }

    /// <summary>Records a JSON object key for duplicate detection. Returns false if the key
    /// was already present (the caller raises its own error: SERE0022 for the json output
    /// method, FOJS0006 for fn:xml-to-json).</summary>
    internal static bool TryAddJsonKey(HashSet<string> seen, string key) => seen.Add(key);

    internal static string SerializeItemAsJson(object? item, bool adaptive, bool allowDuplicateNames = false, XdmInMemoryStore? store = null, string? jsonNodeOutputMethod = null, bool indent = false, int depth = 0)
    {
        if (item == null) return "null";
        // Only the json method escapes the solidus; the adaptive method writes it as it is.
        if (adaptive && !t_jsonKeepsSolidus)
            return WithJsonSolidus(true, () => SerializeItemAsJson(item, adaptive, allowDuplicateNames, store, jsonNodeOutputMethod, indent, depth));

        // Indent only applies to JSON method (not adaptive). When indenting, expand
        // braces/brackets across lines with two-space indentation per depth level.
        var doIndent = indent && !adaptive;
        var colonSep = doIndent ? ": " : ":";

        switch (item)
        {
            case IDictionary<object, object?> map:
            {
                var sb = new StringBuilder();
                sb.Append('{');
                bool first = true;
                var seenKeys = new HashSet<string>(StringComparer.Ordinal);
                foreach (var (key, value) in map)
                {
                    var keyStr = DefaultXsltExecutionContext.StringValueOf(key);
                    // SERE0022: duplicate key names when allow-duplicate-names is no (default for JSON)
                    if (!adaptive && !allowDuplicateNames && !TryAddJsonKey(seenKeys, keyStr))
                        throw new XsltException($"SERE0022: Duplicate key '{keyStr}' in JSON map serialization");
                    if (!first) sb.Append(',');
                    if (doIndent) AppendJsonNewlineIndent(sb, depth + 1);
                    first = false;
                    sb.Append('"');
                    sb.Append(JsonEscapeString(keyStr));
                    sb.Append('"');
                    sb.Append(colonSep);
                    sb.Append(SerializeItemAsJson(value, adaptive, allowDuplicateNames, store, jsonNodeOutputMethod, indent, depth + 1));
                }
                if (!first && doIndent)
                    AppendJsonNewlineIndent(sb, depth);
                sb.Append('}');
                return sb.ToString();
            }
            case List<object?> array:
            {
                var sb = new StringBuilder();
                sb.Append('[');
                for (int i = 0; i < array.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    if (doIndent) AppendJsonNewlineIndent(sb, depth + 1);
                    // Array members that are sequences (object?[]) need flattening
                    if (array[i] is object?[] memberSeq)
                    {
                        if (memberSeq.Length == 1)
                            sb.Append(SerializeItemAsJson(memberSeq[0], adaptive, allowDuplicateNames, store, jsonNodeOutputMethod, indent, depth + 1));
                        else
                        {
                            sb.Append('[');
                            for (int j = 0; j < memberSeq.Length; j++)
                            {
                                if (j > 0) sb.Append(',');
                                if (doIndent) AppendJsonNewlineIndent(sb, depth + 2);
                                sb.Append(SerializeItemAsJson(memberSeq[j], adaptive, allowDuplicateNames, store, jsonNodeOutputMethod, indent, depth + 2));
                            }
                            if (memberSeq.Length > 0 && doIndent)
                                AppendJsonNewlineIndent(sb, depth + 1);
                            sb.Append(']');
                        }
                    }
                    else
                        sb.Append(SerializeItemAsJson(array[i], adaptive, allowDuplicateNames, store, jsonNodeOutputMethod, indent, depth + 1));
                }
                if (array.Count > 0 && doIndent)
                    AppendJsonNewlineIndent(sb, depth);
                sb.Append(']');
                return sb.ToString();
            }
            case bool b:
                return b ? "true" : "false";
            case int i:
                return i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case long l:
                return l.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case double d:
                if (double.IsNaN(d) || double.IsInfinity(d))
                    return "null"; // JSON doesn't support NaN/Infinity
                return DefaultXsltExecutionContext.FormatDouble(d);
            case decimal m:
                // A number serializes as its xs:string cast (Serialization 3.1 §10): .NET decimal
                // keeps the scale it was parsed with, so xs:decimal('15.00') must print 15.
                return PhoenixmlDb.XQuery.Functions.ConcatFunction.FormatDecimalXPath(m);
            case float f:
                if (float.IsNaN(f) || float.IsInfinity(f))
                    return "null";
                return DefaultXsltExecutionContext.FormatFloat(f);
            case string s:
                if (adaptive) return s; // Adaptive mode: strings output as-is (no quotes)
                return $"\"{JsonEscapeString(s)}\"";
            case object?[] seq:
            {
                // Sequence — serialize items
                if (seq.Length == 1) return SerializeItemAsJson(seq[0], adaptive, allowDuplicateNames, store, jsonNodeOutputMethod, indent, depth);
                var sb = new StringBuilder();
                sb.Append('[');
                for (int i = 0; i < seq.Length; i++)
                {
                    if (i > 0) sb.Append(',');
                    if (doIndent) AppendJsonNewlineIndent(sb, depth + 1);
                    sb.Append(SerializeItemAsJson(seq[i], adaptive, allowDuplicateNames, store, jsonNodeOutputMethod, indent, depth + 1));
                }
                if (seq.Length > 0 && doIndent)
                    AppendJsonNewlineIndent(sb, depth);
                sb.Append(']');
                return sb.ToString();
            }
            case PhoenixmlDb.XQuery.Ast.XQueryFunction func:
            {
                // Adaptive mode: function items are implementation-defined (XSLT 3.0 §26.3)
                // JSON mode: function items cannot be serialized (SERE0021)
                if (!adaptive)
                    throw new XsltException("SERE0021: Function items cannot be serialized using JSON output method");
                var funcName = func.Name.LocalName ?? "anonymous";
                return $"function#{funcName}/{func.Arity}";
            }
            case Xdm.Nodes.XdmNode node:
            {
                // An attribute or namespace node that is not in an element cannot be serialized by
                // the json method, whatever json-node-output-method is (Serialization 3.1 §2,
                // sequence normalization: SENR0001). The adaptive method writes it.
                if (!adaptive && node is Xdm.Nodes.XdmAttribute or Xdm.Nodes.XdmNamespace)
                    throw new XsltException(node is Xdm.Nodes.XdmAttribute
                        ? "SENR0001: The json output method cannot serialize an attribute node that is not in an element"
                        : "SENR0001: The json output method cannot serialize a namespace node that is not in an element");
                // Adaptive mode always serializes nodes as XML
                if (adaptive)
                    return SerializeXdmNodeAsXml(node, store);
                // JSON mode: json-node-output-method controls how nodes are serialized
                // Default is "xml" per XSLT 3.0 spec §26.1. When "html"/"xhtml", the node is
                // serialized using that output method (markup, Content-Type meta, HTML void-element
                // handling) and the resulting markup becomes the JSON string value — NOT reduced to
                // the node's string-value (output-0702 / output-0716 / output-0717).
                var nodeMethod = jsonNodeOutputMethod ?? "xml";
                if (nodeMethod == "xml")
                {
                    var xml = SerializeXdmNodeAsXml(node, store, omitXmlDeclaration: true);
                    return $"\"{JsonEscapeString(xml)}\"";
                }
                if (nodeMethod == "html" || nodeMethod == "xhtml")
                {
                    var htmlMethod = nodeMethod == "xhtml" ? OutputMethod.Xhtml : OutputMethod.Html;
                    var markup = SerializeXdmNodeAsXml(node, store, omitXmlDeclaration: true);
                    // Reuse the primary html/xhtml serialization: void-element minimization and the
                    // injected Content-Type <meta> as the first child of <head> (same treatment the
                    // non-streaming primary path applies).
                    markup = ResultWriter.Write(markup, new ResultWriter.Steps(
                        htmlMethod, RedefaultNamespaces: false, HtmlForms: true,
                        ContentTypeMeta: new XsltOutput { Method = htmlMethod }, Indent: false, SuppressIndentation: null));
                    return $"\"{JsonEscapeString(markup)}\"";
                }
                // text method: use string value
                var nodeStr = node.StringValue ?? "";
                return $"\"{JsonEscapeString(nodeStr)}\"";
            }
            default:
                // Other atomic values: serialize as JSON string
                var strVal = DefaultXsltExecutionContext.StringValueOf(item);
                if (adaptive) return strVal;
                return $"\"{JsonEscapeString(strVal)}\"";
        }
    }

    /// <summary>
    /// Serializes an XDM node as XML markup for adaptive output.
    /// For documents and elements, uses the node store for full tree serialization.
    /// </summary>
    private static string SerializeXdmNodeAsXml(Xdm.Nodes.XdmNode node, XdmInMemoryStore? store = null, bool omitXmlDeclaration = false)
    {
        switch (node)
        {
            case Xdm.Nodes.XdmAttribute attr:
                return $"{(!string.IsNullOrEmpty(attr.Prefix) ? attr.Prefix + ":" : "")}{attr.LocalName}=\"{attr.Value}\"";
            case Xdm.Nodes.XdmComment comment:
                return $"<!--{comment.StringValue}-->";
            case Xdm.Nodes.XdmProcessingInstruction pi:
                return $"<?{pi.Target} {pi.StringValue}?>";
            // A text node is written as markup, as its XML serialization (Serialization 3.1 §10,
            // json-node-output-method): "<", "&" and ">" escaped, CR as a character reference.
            case Xdm.Nodes.XdmText text:
                return DefaultXsltExecutionContext.EscapeText(text.Value ?? "");
            case Xdm.Nodes.XdmDocument:
            case Xdm.Nodes.XdmElement:
                if (store != null)
                    return SerializeNodeTreeAsXml(node, store, omitXmlDeclaration);
                return node.StringValue ?? "";
            default:
                return node.StringValue ?? "";
        }
    }

    /// <summary>
    /// Serializes an XDM document or element node to XML markup using the node store.
    /// </summary>
    private static string SerializeNodeTreeAsXml(Xdm.Nodes.XdmNode node, XdmInMemoryStore store, bool omitXmlDeclaration = false)
    {
        var sb = new System.Text.StringBuilder();

        if (node is Xdm.Nodes.XdmDocument doc)
        {
            if (!omitXmlDeclaration)
                sb.Append("<?xml version=\"1.0\" encoding=\"UTF-8\"?>");
            foreach (var childId in doc.Children)
            {
                var child = store.GetNode(childId);
                if (child != null)
                    SerializeNodeTreeRecursive(child, store, sb);
            }
        }
        else
        {
            SerializeNodeTreeRecursive(node, store, sb);
        }
        return sb.ToString();
    }

    private static void SerializeNodeTreeRecursive(Xdm.Nodes.XdmNode node, XdmInMemoryStore store, System.Text.StringBuilder sb)
    {
        switch (node)
        {
            case Xdm.Nodes.XdmElement elem:
            {
                var ns = store.GetNamespaceUri(elem.Namespace) ?? "";
                var name = !string.IsNullOrEmpty(elem.Prefix) ? $"{elem.Prefix}:{elem.LocalName}" : elem.LocalName;
                sb.Append('<').Append(name);

                // Namespace declarations
                foreach (var nsDecl in elem.NamespaceDeclarations)
                {
                    var declUri = store.GetNamespaceUri(nsDecl.Namespace) ?? "";
                    if (string.IsNullOrEmpty(nsDecl.Prefix))
                        sb.Append(" xmlns=\"").Append(declUri).Append('"');
                    else
                        sb.Append(" xmlns:").Append(nsDecl.Prefix).Append("=\"").Append(declUri).Append('"');
                }

                // Attributes
                foreach (var attrId in elem.Attributes)
                {
                    if (store.GetNode(attrId) is Xdm.Nodes.XdmAttribute attr)
                    {
                        var attrName = !string.IsNullOrEmpty(attr.Prefix) ? $"{attr.Prefix}:{attr.LocalName}" : attr.LocalName;
                        sb.Append(' ').Append(attrName).Append("=\"");
                        AppendEscapedXmlAttribute(sb, attr.Value);
                        sb.Append('"');
                    }
                }

                if (elem.Children.Count == 0)
                {
                    sb.Append("/>");
                }
                else
                {
                    sb.Append('>');
                    foreach (var childId in elem.Children)
                    {
                        var child = store.GetNode(childId);
                        if (child != null)
                            SerializeNodeTreeRecursive(child, store, sb);
                    }
                    sb.Append("</").Append(name).Append('>');
                }
                break;
            }
            case Xdm.Nodes.XdmText text:
                AppendEscapedXmlText(sb, text.Value ?? "");
                break;
            case Xdm.Nodes.XdmComment comment:
                sb.Append("<!--").Append(comment.Value).Append("-->");
                break;
            case Xdm.Nodes.XdmProcessingInstruction pi:
                sb.Append("<?").Append(pi.Target).Append(' ').Append(pi.Value).Append("?>");
                break;
        }
    }

    private static void AppendEscapedXmlAttribute(System.Text.StringBuilder sb, string value)
        => CharacterEscaper.AppendXmlAttribute(sb, value);

    private static void AppendEscapedXmlText(System.Text.StringBuilder sb, string value)
        => CharacterEscaper.AppendXmlText(sb, value);

    /// <summary>Whether one of the named character maps, or a map it uses, maps the character.</summary>
    private static bool MapsCharacter(IEnumerable<QName> names, IReadOnlyDictionary<QName, XsltCharacterMap> maps, int codepoint, HashSet<QName> seen)
    {
        foreach (var name in names)
        {
            if (!seen.Add(name) || !maps.TryGetValue(name, out var map))
                continue;
            if (map.Mappings.ContainsKey(codepoint) || MapsCharacter(map.UseCharacterMaps, maps, codepoint, seen))
                return true;
        }
        return false;
    }

    internal static string JsonEscapeString(string s)
    {
        var sb = new StringBuilder(s.Length + 8);
        XsltXmlToJsonFunction.AppendJsonString(s, sb);
        // The json output method writes a solidus as \/ (Serialization 3.1 §10), as
        // PhoenixmlDb.XQuery's serializer does and the QT3 serialization tests expect
        // ("<a>b<\/a>"); markup in a string then holds no "</" (W3C output-0702). Not where a
        // character map maps the solidus: that is how a stylesheet keeps it as it is (output-0708).
        if (!t_jsonKeepsSolidus && s.Contains('/', StringComparison.Ordinal))
            sb.Replace("/", "\\/");
        return sb.ToString();
    }

    // Set around one JSON serialization, which is synchronous: whether the character maps in
    // effect map the solidus, so JsonEscapeString leaves it to them (see there).
    [ThreadStatic]
    private static bool t_jsonKeepsSolidus;

    /// <summary>Runs a JSON serialization with the solidus escaped, or left to the character maps.</summary>
    internal static T WithJsonSolidus<T>(bool keep, Func<T> serialize)
    {
        var saved = t_jsonKeepsSolidus;
        t_jsonKeepsSolidus = keep;
        try { return serialize(); }
        finally { t_jsonKeepsSolidus = saved; }
    }

    /// <summary>
    /// Whether the character maps the output uses (its own, and extra ones such as those of an
    /// xsl:result-document) map the solidus.
    /// </summary>
    internal bool JsonKeepsSolidus(XsltOutput? decl, IReadOnlyList<QName>? extra)
    {
        var maps = new Dictionary<QName, XsltCharacterMap>(decl?.PackageStylesheet?.CharacterMaps ?? _stylesheet.CharacterMaps);
        foreach (var (k, v) in _runtimeCharacterMaps)
            maps[k] = v;
        return maps.Count > 0
            && MapsCharacter([.. decl?.UseCharacterMaps ?? [], .. extra ?? []], maps, '/', []);
    }

    /// <summary>
    /// Serializes an XDM item in adaptive output mode.
    /// Maps use XPath map{} notation, arrays use [...], strings are unquoted,
    /// and orphan attributes use name="value" format.
    /// </summary>
    internal static string SerializeItemAdaptive(object? item, XdmInMemoryStore? store = null)
    {
        if (item == null) return "";

        switch (item)
        {
            case Xdm.Nodes.XdmAttribute attr:
            {
                // Orphan attribute: name="value" format
                var sb = new StringBuilder();
                if (!string.IsNullOrEmpty(attr.Prefix))
                {
                    sb.Append(attr.Prefix);
                    sb.Append(':');
                }
                sb.Append(attr.LocalName);
                sb.Append("=\"");
                sb.Append(attr.Value);
                sb.Append('"');
                return sb.ToString();
            }
            case IDictionary<object, object?> map:
            {
                var sb = new StringBuilder();
                sb.Append("map{");
                bool first = true;
                foreach (var (key, value) in map)
                {
                    if (!first) sb.Append(',');
                    first = false;
                    var keyStr = DefaultXsltExecutionContext.StringValueOf(key);
                    // Key is always quoted in map{} notation
                    sb.Append('"');
                    sb.Append(keyStr);
                    sb.Append("\":");
                    sb.Append(SerializeItemAdaptive(value, store));
                }
                sb.Append('}');
                return sb.ToString();
            }
            case List<object?> array:
            {
                var sb = new StringBuilder();
                sb.Append('[');
                for (int i = 0; i < array.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(SerializeItemAdaptive(array[i], store));
                }
                sb.Append(']');
                return sb.ToString();
            }
            case bool b:
                return b ? "true" : "false";
            case int i:
                return i.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case long l:
                return l.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case double d:
                return DefaultXsltExecutionContext.FormatDouble(d);
            case decimal m:
                return m.ToString(System.Globalization.CultureInfo.InvariantCulture);
            case float f:
                return DefaultXsltExecutionContext.FormatFloat(f);
            case PhoenixmlDb.XQuery.Ast.XQueryFunction func:
            {
                var funcName = func.Name.LocalName ?? "anonymous";
                return $"function#{funcName}/{func.Arity}";
            }
            case Xdm.Nodes.XdmNode node when node is not Xdm.Nodes.XdmAttribute:
                return SerializeXdmNodeAsXml(node, store);
            // A sequence — a map entry declared element()+, say — arrives as object?[]. Without
            // this it fell to the default arm and became its string value ("a b") rather than
            // the markup of each item. XPath 3.1 §27.7: space-separated, no parentheses.
            case object?[] seq:
                return string.Join(" ", seq.Where(x => x != null)
                    .Select(x => SerializeItemAdaptive(x, store)));
            default:
                return DefaultXsltExecutionContext.StringValueOf(item);
        }
    }

    /// <summary>
    /// The html method's inline elements: no newline is put before or after their tags when
    /// indenting, since one would add a space to the text around them. Every other element,
    /// one not named here or not in HTML at all, is a block, put on a line of its own. This is
    /// the list Saxon-HE 12.10 uses (probed element by element). The list was the other way
    /// round, of blocks, and it named br, so a newline went before a br inside text and around
    /// the tags of elements it did not know (W3C include-0101, attribute-0701).
    /// </summary>
    internal static readonly HashSet<string> HtmlInlineElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "a", "abbr", "acronym", "applet", "area", "audio", "b", "basefont", "bdi", "bdo", "big", "br",
        "button", "canvas", "cite", "code", "data", "datalist", "del", "dfn", "em", "embed", "font",
        "i", "iframe", "img", "input", "ins", "kbd", "label", "map", "mark", "meter", "noscript",
        "object", "output", "picture", "progress", "q", "ruby", "s", "samp", "script", "select",
        "small", "span", "strike", "strong", "sub", "sup", "template", "textarea", "time", "tt",
        "u", "var", "video", "wbr",
    };

    /// <summary>
    /// Inserts a DOCTYPE declaration into the output, after any XML declaration and before the root element.
    /// Per the serialization spec:
    ///   - If both public and system: &lt;!DOCTYPE root PUBLIC "public" "system"&gt;
    ///   - If only system: &lt;!DOCTYPE root SYSTEM "system"&gt;
    /// </summary>
    /// <summary>
    /// The XML declaration and the DOCTYPE in front of an indented result, laid out as Saxon-HE 10.9
    /// writes them (<c>phx:indent-style="saxon-he-10"</c>, xslt#499). The DOCTYPE's identifiers go on
    /// a line of their own, indented by two spaces. With the xml method a newline goes before the
    /// DOCTYPE (also when there is no declaration) and before the document; with the xhtml method
    /// the DOCTYPE follows the declaration on its line, and the document follows the declaration.
    /// </summary>
    internal static string SaxonHe10Prolog(string output, XsltOutput decl)
    {
        var xhtml = decl.EffectiveMethod == OutputMethod.Xhtml;
        var sb = new StringBuilder();
        var hasDeclaration = decl.OmitXmlDeclaration != true;
        if (hasDeclaration)
        {
            sb.Append("<?xml version=\"").Append(decl.Version ?? "1.0").Append("\" encoding=\"").Append(decl.Encoding ?? "UTF-8").Append('"');
            if (decl.Standalone.HasValue)
                sb.Append(decl.Standalone.Value ? " standalone=\"yes\"" : " standalone=\"no\"");
            sb.Append("?>");
        }
        string? doctype = null;
        if (!string.IsNullOrEmpty(decl.DoctypeSystem) && RootElementName(output) is { } root)
        {
            doctype = decl.DoctypePublic != null
                ? $"<!DOCTYPE {root}\n  PUBLIC \"{decl.DoctypePublic}\" \"{decl.DoctypeSystem}\">"
                : $"<!DOCTYPE {root}\n  SYSTEM \"{decl.DoctypeSystem}\">";
        }
        if (xhtml)
        {
            if (doctype != null)
                sb.Append(doctype).Append('\n');
        }
        else
        {
            if (doctype != null)
                sb.Append('\n').Append(doctype);
            if ((hasDeclaration || doctype != null) && output.Length > 0 && output[0] == '<')
                sb.Append('\n');
        }
        return sb.Append(output).ToString();
    }

    /// <summary>The name of the first element of a result, or null.</summary>
    private static string? RootElementName(string output)
    {
        var i = 0;
        while (i < output.Length)
        {
            i = output.IndexOf('<', i);
            if (i < 0 || i + 1 >= output.Length)
                return null;
            var next = output[i + 1];
            if (next == '?')
            {
                i = output.IndexOf("?>", i, StringComparison.Ordinal);
                if (i < 0) return null;
                continue;
            }
            if (next == '!')
            {
                i = output.IndexOf('>', i);
                if (i < 0) return null;
                continue;
            }
            var end = i + 1;
            while (end < output.Length && !char.IsWhiteSpace(output[end]) && output[end] != '/' && output[end] != '>')
                end++;
            return output[(i + 1)..end];
        }
        return null;
    }

    internal static string InsertDoctype(string output, string? doctypePublic, string doctypeSystem)
    {
        // Find the root element name
        var searchStart = 0;
        if (output.StartsWith("<?xml", StringComparison.Ordinal))
        {
            var declEnd = output.IndexOf("?>", StringComparison.Ordinal);
            if (declEnd >= 0)
                searchStart = declEnd + 2;
        }

        // Skip the BOM if present
        if (searchStart < output.Length && output[searchStart] == '\uFEFF')
            searchStart++;

        // Find the first element start tag
        var elemStart = output.IndexOf('<', searchStart);
        while (elemStart >= 0 && elemStart < output.Length - 1)
        {
            var nextChar = output[elemStart + 1];
            // Skip processing instructions, comments
            if (nextChar == '?' || nextChar == '!')
            {
                elemStart = output.IndexOf('<', elemStart + 1);
                continue;
            }
            break;
        }

        if (elemStart < 0 || elemStart >= output.Length - 1)
            return output;

        // Extract the root element name
        var nameStart = elemStart + 1;
        var nameEnd = nameStart;
        while (nameEnd < output.Length && output[nameEnd] != ' ' && output[nameEnd] != '>'
               && output[nameEnd] != '/' && output[nameEnd] != '\t' && output[nameEnd] != '\n'
               && output[nameEnd] != '\r')
            nameEnd++;

        if (nameEnd <= nameStart)
            return output;

        var rootName = output[nameStart..nameEnd];

        // Build the DOCTYPE declaration. Each identifier is wrapped in double quotes,
        // unless it contains a '"' character, in which case single quotes are used so the
        // output stays well-formed (Serialization 3.0; XSLT test output-0311). An identifier
        // containing both quote characters is a serialization error, but is not emitted here.
        string doctype;
        if (doctypePublic != null)
            doctype = $"<!DOCTYPE {rootName} PUBLIC {QuoteDoctypeId(doctypePublic)} {QuoteDoctypeId(doctypeSystem)}>";
        else
            doctype = $"<!DOCTYPE {rootName} SYSTEM {QuoteDoctypeId(doctypeSystem)}>";

        // Insert before the root element, with a newline separator
        return output[..elemStart] + doctype + "\n" + output[elemStart..];
    }

    /// <summary>
    /// Wraps a doctype public/system identifier in quotes for the DOCTYPE declaration.
    /// Uses double quotes normally, but single quotes when the identifier contains a '"'
    /// character so the declaration remains well-formed (Serialization 3.0).
    /// </summary>
    private static string QuoteDoctypeId(string id)
        => id.Contains('"', StringComparison.Ordinal) ? $"'{id}'" : $"\"{id}\"";

    /// <summary>
    /// True when the html/xhtml output method should emit an HTML5 DOCTYPE, i.e. the html-version
    /// serialization parameter is present and parses to a decimal &gt;= 5.0 (leading/trailing
    /// whitespace tolerated per attribute-value normalization).
    /// </summary>
    internal static bool Html5DoctypeApplies(XsltOutput outputDecl)
    {
        var hv = outputDecl.HtmlVersion?.Trim();
        if (string.IsNullOrEmpty(hv))
            return false;
        return decimal.TryParse(hv, NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v >= 5.0m;
    }

    /// <summary>
    /// Inserts an HTML5 DOCTYPE declaration ("&lt;!DOCTYPE name&gt;") immediately before the
    /// document element, after any XML declaration/BOM and any leading comments or processing
    /// instructions. The doctype name is the serialized qualified name of the document element
    /// (case-preserving) so "&lt;HTML&gt;" yields "&lt;!DOCTYPE HTML&gt;" per the serialization spec.
    /// </summary>
    private static string InsertHtml5Doctype(string output, bool newline = true)
    {
        var searchStart = 0;
        if (output.StartsWith("<?xml", StringComparison.Ordinal))
        {
            var declEnd = output.IndexOf("?>", StringComparison.Ordinal);
            if (declEnd >= 0)
                searchStart = declEnd + 2;
        }
        if (searchStart < output.Length && output[searchStart] == '\uFEFF')
            searchStart++;

        var elemStart = FindDocumentElementStart(output, searchStart);
        if (elemStart < 0 || elemStart >= output.Length - 1)
            return output;

        var nameStart = elemStart + 1;
        var nameEnd = nameStart;
        while (nameEnd < output.Length && output[nameEnd] != ' ' && output[nameEnd] != '>'
               && output[nameEnd] != '/' && output[nameEnd] != '\t' && output[nameEnd] != '\n'
               && output[nameEnd] != '\r')
            nameEnd++;
        if (nameEnd <= nameStart)
            return output;

        var rootName = output[nameStart..nameEnd];

        // The HTML5 DOCTYPE is emitted only when the document element is the "html" element
        // (Serialization 3.0; output-0213 expects no DOCTYPE when the root is e.g. <body>, and
        // output-0724 when the root is <input>). The match is on the local name, case-insensitively
        // (<HTML>/<HtMl> still qualify), and the emitted name preserves the element's exact spelling.
        var localName = rootName;
        var colon = rootName.IndexOf(':', StringComparison.Ordinal);
        if (colon >= 0)
            localName = rootName[(colon + 1)..];
        if (!localName.Equals("html", StringComparison.OrdinalIgnoreCase))
            return output;

        return output[..elemStart] + $"<!DOCTYPE {rootName}>" + (newline ? "\n" : "") + output[elemStart..];
    }

    /// <summary>
    /// Returns the index of the '&lt;' that opens the document (root) element, skipping any
    /// leading processing instructions and comments, starting the scan at <paramref name="from"/>.
    /// Returns -1 if no element start tag is found.
    /// </summary>
    internal static int FindDocumentElementStart(string output, int from)
    {
        var elemStart = output.IndexOf('<', from);
        while (elemStart >= 0 && elemStart < output.Length - 1)
        {
            var nextChar = output[elemStart + 1];
            if (nextChar == '?' || nextChar == '!')
            {
                elemStart = output.IndexOf('<', elemStart + 1);
                continue;
            }
            break;
        }
        return elemStart;
    }

    /// <summary>
    /// Returns the namespace URI of the document (root) element as declared in the serialized
    /// output — the value of its default <c>xmlns</c> declaration, or the <c>xmlns:prefix</c>
    /// declaration matching its prefix — or the empty string when the root is in no namespace.
    /// Used to distinguish a genuine XHTML-namespace document from a foreign-namespace one.
    /// </summary>
    /// <summary>
    /// Resolves the Serialization 4.0 default output method from a serialized result tree, for use
    /// only when <c>xsl:output</c> specified no explicit method. Returns <see cref="OutputMethod.Html"/>
    /// when the document element is named <c>html</c> (matched case-sensitively, lowercase) in no
    /// namespace, <see cref="OutputMethod.Xhtml"/> when it is <c>html</c> in the XHTML namespace, and
    /// <c>null</c> (keep the xml default) for any other document element or a foreign-namespace
    /// <c>html</c>.
    /// </summary>
    /// <summary>
    /// True when a version attribute says 1.0. An XHTML <c>html</c> document element defaults the
    /// principal result to the xhtml method, except when the principal stylesheet module's
    /// effective version is 1.0: the method stays xml (XSLT 3.0 §26.1, W3C backwards-019; Saxon
    /// does the same). The rule is for a result generated implicitly: one an explicit
    /// xsl:result-document wrote keeps xhtml (backwards-019b).
    /// </summary>
    private static bool IsVersion10(string? version)
        => decimal.TryParse(version, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) && v == 1.0m;

    private static OutputMethod? ResolveDefaultOutputMethod(string output)
    {
        var searchStart = 0;
        if (output.StartsWith("<?xml", StringComparison.Ordinal))
        {
            var declEnd = output.IndexOf("?>", StringComparison.Ordinal);
            if (declEnd >= 0)
                searchStart = declEnd + 2;
        }
        if (searchStart < output.Length && output[searchStart] == '\uFEFF')
            searchStart++;

        var elemStart = FindDocumentElementStart(output, searchStart);
        if (elemStart < 0 || elemStart >= output.Length - 1)
            return null;

        var nameStart = elemStart + 1;
        var nameEnd = nameStart;
        while (nameEnd < output.Length)
        {
            var c = output[nameEnd];
            if (c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '>' || c == '/')
                break;
            nameEnd++;
        }
        if (nameEnd <= nameStart)
            return null;

        var qname = output[nameStart..nameEnd];
        var colon = qname.IndexOf(':', StringComparison.Ordinal);
        var localName = colon >= 0 ? qname[(colon + 1)..] : qname;
        // Match the document-element local name `html` CASE-SENSITIVELY (lowercase only). The
        // default output-method resolution promotes an html-rooted result to the html/xhtml method,
        // which injects the Content-Type meta, the HTML5 DOCTYPE, and the html indentation default.
        // The W3C conformance suite pins this to lowercase: a lowercase <html> root defaults to the
        // html method with an injected meta (decl/output output-0715/0130), while an UPPERCASE
        // <HTML> document element keeps the xml default and gets NO injected meta (insn/sequence
        // sequence-0601, a copy transform of an uppercase-HTML source). A case-insensitive match
        // wrongly promoted <HTML> to the html method and corrupted that assert-xml result tree.
        // Note: this is only the default-method *selection*. Once a method is chosen, the html/xhtml
        // method's own element handling (void elements, script/style raw text, the HTML5 DOCTYPE
        // name) remains case-insensitive as the serialization spec requires.
        if (!localName.Equals("html", StringComparison.Ordinal))
            return null;

        var rootNs = GetRootElementNamespace(output);
        if (rootNs.Length == 0)
            return OutputMethod.Html;
        if (rootNs == "http://www.w3.org/1999/xhtml")
            return OutputMethod.Xhtml;
        return null; // foreign-namespace <html> is not an HTML/XHTML result — keep xml.
    }

    private static string GetRootElementNamespace(string output)
    {
        var searchStart = 0;
        if (output.StartsWith("<?xml", StringComparison.Ordinal))
        {
            var declEnd = output.IndexOf("?>", StringComparison.Ordinal);
            if (declEnd >= 0)
                searchStart = declEnd + 2;
        }
        var elemStart = FindDocumentElementStart(output, searchStart);
        if (elemStart < 0)
            return "";
        var tagEnd = output.IndexOf('>', elemStart);
        if (tagEnd < 0)
            return "";
        var tag = output.Substring(elemStart, tagEnd - elemStart + 1);

        var nameEnd = 1;
        while (nameEnd < tag.Length && tag[nameEnd] != ' ' && tag[nameEnd] != '>' && tag[nameEnd] != '/'
               && tag[nameEnd] != '\t' && tag[nameEnd] != '\n' && tag[nameEnd] != '\r')
            nameEnd++;
        var qname = tag[1..nameEnd];
        var colon = qname.IndexOf(':', StringComparison.Ordinal);
        var declName = colon >= 0 ? "xmlns:" + qname[..colon] : "xmlns";
        return ExtractStartTagAttributeValue(tag, declName);
    }

    /// <summary>
    /// Extracts the quoted value of the attribute named <paramref name="attrName"/> from the
    /// serialized start tag <paramref name="tag"/>, matching whole attribute names only. Returns
    /// the empty string when the attribute is absent.
    /// </summary>
    private static string ExtractStartTagAttributeValue(string tag, string attrName)
    {
        var from = 0;
        while (true)
        {
            var idx = tag.IndexOf(attrName, from, StringComparison.Ordinal);
            if (idx < 0)
                return "";
            var before = idx == 0 ? ' ' : tag[idx - 1];
            var afterIdx = idx + attrName.Length;
            var after = afterIdx < tag.Length ? tag[afterIdx] : '\0';
            var boundedBefore = before == ' ' || before == '\t' || before == '\n' || before == '\r';
            var boundedAfter = after == '=' || after == ' ' || after == '\t';
            if (boundedBefore && boundedAfter)
            {
                var eq = tag.IndexOf('=', afterIdx);
                if (eq < 0)
                    return "";
                var q = eq + 1;
                while (q < tag.Length && (tag[q] == ' ' || tag[q] == '\t'))
                    q++;
                if (q >= tag.Length || (tag[q] != '"' && tag[q] != '\''))
                    return "";
                var quote = tag[q];
                var end = tag.IndexOf(quote, q + 1);
                return end < 0 ? "" : tag.Substring(q + 1, end - q - 1);
            }
            from = idx + attrName.Length;
        }
    }

    /// <summary>
    /// URI-valued HTML attributes whose values should be percent-encoded when
    /// escape-uri-attributes is enabled (default for HTML/XHTML output).
    /// </summary>
    private static readonly HashSet<string> HtmlUriAttributes = new(StringComparer.OrdinalIgnoreCase)
    {
        "href", "src", "action", "cite", "data", "formaction", "poster", "srcset", "usemap"
    };

    /// <summary>
    /// Applies URI escaping to URI-valued HTML attributes: percent-encodes non-ASCII characters
    /// as required by the serialization spec when escape-uri-attributes="yes".
    /// </summary>
    internal static string EscapeUriAttributes(string output, bool percentEncode = true)
    {
        // Process attribute values in URI-valued attributes
        var sb = new StringBuilder(output.Length);
        int pos = 0;
        while (pos < output.Length)
        {
            if (output[pos] == '<' && pos + 1 < output.Length && output[pos + 1] != '/' && output[pos + 1] != '!')
            {
                // Find end of tag
                var tagEnd = output.IndexOf('>', pos);
                if (tagEnd < 0) { sb.Append(output, pos, output.Length - pos); break; }

                var tag = output.AsSpan(pos, tagEnd - pos + 1);

                // Check for attributes within the tag
                var tagStr = output[pos..(tagEnd + 1)];
                var processed = EscapeUriAttributesInTag(tagStr, percentEncode);
                sb.Append(processed);
                pos = tagEnd + 1;
            }
            else
            {
                sb.Append(output[pos]);
                pos++;
            }
        }
        return sb.ToString();
    }

    private static string EscapeUriAttributesInTag(string tag, bool percentEncode)
    {
        // Simple attribute pattern: attrname="value" or attrname='value'
        var sb = new StringBuilder(tag.Length);
        int i = 0;

        // Skip past the element name
        while (i < tag.Length && tag[i] != ' ' && tag[i] != '\t' && tag[i] != '\n'
               && tag[i] != '\r' && tag[i] != '>' && tag[i] != '/')
        {
            sb.Append(tag[i]);
            i++;
        }

        while (i < tag.Length)
        {
            if (tag[i] == '>' || (tag[i] == '/' && i + 1 < tag.Length && tag[i + 1] == '>'))
            {
                sb.Append(tag, i, tag.Length - i);
                break;
            }

            // Skip whitespace
            if (char.IsWhiteSpace(tag[i]))
            {
                sb.Append(tag[i]);
                i++;
                continue;
            }

            // Try to parse attribute name
            var nameStart = i;
            while (i < tag.Length && tag[i] != '=' && tag[i] != ' ' && tag[i] != '>'
                   && tag[i] != '/' && tag[i] != '\t')
                i++;

            var attrName = tag[nameStart..i];

            // Skip whitespace before =
            while (i < tag.Length && char.IsWhiteSpace(tag[i])) { sb.Append(tag[nameStart..i]); nameStart = i; i++; }

            if (i >= tag.Length || tag[i] != '=')
            {
                sb.Append(tag, nameStart, i - nameStart);
                continue;
            }

            sb.Append(tag, nameStart, i - nameStart);
            sb.Append('=');
            i++; // skip =

            // Skip whitespace after =
            while (i < tag.Length && char.IsWhiteSpace(tag[i])) { sb.Append(tag[i]); i++; }

            if (i >= tag.Length) break;

            var quote = tag[i];
            if (quote != '"' && quote != '\'')
            {
                sb.Append(tag[i]);
                i++;
                continue;
            }

            sb.Append(quote);
            i++; // skip opening quote

            var valueStart = i;
            while (i < tag.Length && tag[i] != quote) i++;
            var attrValue = tag[valueStart..i];

            if (HtmlUriAttributes.Contains(attrName))
            {
                // Percent-encode non-ASCII characters in URI attribute values when
                // escape-uri-attributes="yes". When "no", leave the value otherwise untouched but
                // still emit a double quote as a numeric character reference (&#34;) rather than the
                // named entity &quot; (output-0103c).
                sb.Append(percentEncode
                    ? EscapeUriAttributeValue(attrValue)
                    : attrValue.Replace("&quot;", "&#34;", StringComparison.Ordinal));
            }
            else
            {
                sb.Append(attrValue);
            }

            if (i < tag.Length)
            {
                sb.Append(quote); // closing quote
                i++;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Serializes a URI-valued HTML/XHTML attribute value under escape-uri-attributes="yes".
    /// The input is the already-serialized attribute text, so it may contain numeric character
    /// references (e.g. control chars the XML serializer emitted as &amp;#x96;) and XML entity
    /// escapes. It is first decoded to its logical characters (NFC-normalized), then re-emitted:
    /// each character outside printable ASCII is percent-encoded as its UTF-8 octets; the
    /// XML-significant characters &lt; &gt; &amp; " are (re-)escaped; and ASCII characters —
    /// including an existing '%' from a %xx sequence — pass through literally so they are never
    /// double-encoded. Matches the W3C Serialization URI-escaping rule for HTML/XHTML output
    /// (output-0102b/0102c).
    /// </summary>
    private static string EscapeUriAttributeValue(string rawValue)
    {
        var logical = DecodeXmlReferences(rawValue);
        // Normalize to Unicode NFC before mapping to UTF-8 octets. Source documents may hold
        // combining sequences (e.g. "a" + U+030A) that must be percent-encoded as the composed
        // codepoint (U+00E5 → %C3%A5), matching the serialization spec and the XQuery serializer
        // (output-0101/a/b).
        logical = logical.Normalize(System.Text.NormalizationForm.FormC);

        var sb = new StringBuilder(logical.Length * 2);
        for (int i = 0; i < logical.Length; i++)
        {
            char c = logical[i];
            switch (c)
            {
                case '<': sb.Append("&lt;"); continue;
                case '>': sb.Append("&gt;"); continue;
                case '&': sb.Append("&amp;"); continue;
                case '"': sb.Append("&#34;"); continue;
            }
            if (c <= 127)
            {
                sb.Append(c);
                continue;
            }
            // Non-ASCII: percent-encode the codepoint's UTF-8 octets (combining surrogate pairs).
            int cp;
            if (char.IsHighSurrogate(c) && i + 1 < logical.Length && char.IsLowSurrogate(logical[i + 1]))
            {
                cp = char.ConvertToUtf32(c, logical[i + 1]);
                i++;
            }
            else
            {
                cp = c;
            }
            foreach (var b in System.Text.Encoding.UTF8.GetBytes(char.ConvertFromUtf32(cp)))
                sb.Append(System.Globalization.CultureInfo.InvariantCulture, $"%{b:X2}");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Decodes the XML entity references (&amp;lt; &amp;gt; &amp;amp; &amp;quot; &amp;apos;) and
    /// numeric character references (&amp;#nnn; / &amp;#xhh;) that appear in a serialized attribute
    /// value back to their logical characters. Used before URI-escaping so a control character the
    /// serializer wrote as a character reference is percent-encoded rather than left as a reference.
    /// </summary>
    private static string DecodeXmlReferences(string s)
    {
        if (s.IndexOf('&', StringComparison.Ordinal) < 0)
            return s;

        var sb = new StringBuilder(s.Length);
        int i = 0;
        while (i < s.Length)
        {
            if (s[i] == '&')
            {
                int semi = s.IndexOf(';', i + 1);
                if (semi > i)
                {
                    var ent = s.Substring(i + 1, semi - i - 1);
                    string? decoded = ent switch
                    {
                        "lt" => "<",
                        "gt" => ">",
                        "amp" => "&",
                        "quot" => "\"",
                        "apos" => "'",
                        _ => null
                    };
                    if (decoded == null && ent.Length > 1 && ent[0] == '#')
                    {
                        var num = ent.AsSpan(1);
                        bool ok;
                        int cp;
                        if (num.Length > 1 && (num[0] == 'x' || num[0] == 'X'))
                            ok = int.TryParse(num[1..], System.Globalization.NumberStyles.HexNumber,
                                System.Globalization.CultureInfo.InvariantCulture, out cp);
                        else
                            ok = int.TryParse(num, System.Globalization.NumberStyles.Integer,
                                System.Globalization.CultureInfo.InvariantCulture, out cp);
                        if (ok && cp >= 0 && cp <= 0x10FFFF && !(cp >= 0xD800 && cp <= 0xDFFF))
                            decoded = char.ConvertFromUtf32(cp);
                    }
                    if (decoded != null)
                    {
                        sb.Append(decoded);
                        i = semi + 1;
                        continue;
                    }
                }
            }
            sb.Append(s[i]);
            i++;
        }
        return sb.ToString();
    }

    /// <summary>The namespace declarations of one start tag: prefix ("" for the default) and URI.</summary>
    internal static List<(string Prefix, string Uri)> NamespaceDeclarationsOf(ReadOnlySpan<char> tag)
    {
        var found = new List<(string, string)>();
        foreach (System.Text.RegularExpressions.Match m in s_namespaceDeclaration.Matches(tag.ToString()))
            found.Add((m.Groups[1].Success ? m.Groups[1].Value : "", System.Net.WebUtility.HtmlDecode(m.Groups[2].Success ? m.Groups[2].Value : m.Groups[3].Value)));
        return found;
    }

    private static readonly System.Text.RegularExpressions.Regex s_namespaceDeclaration =
        new("""\sxmlns(?::([^\s=/>]+))?\s*=\s*(?:"([^"]*)"|'([^']*)')""", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Indents serialized XML in one streaming pass: the text is read with an XmlReader and
    /// written again with the indentation an indenting XmlWriter gives, so the bytes are those
    /// of the earlier pass. That pass read the whole result into an XDocument first, which held
    /// the result three times over (a 1.96 MB result had a 118.5 MB peak, #400), and a second
    /// pass over the text then took out the indentation of suppress-indentation elements by
    /// local name only. Here a suppress-indentation element is matched by its expanded QName
    /// (Serialization 3.1 §7.1), and its content is not indented.
    /// </summary>
    /// <remarks>
    /// The rules are XmlWriter's (Indent = true): a start tag, a comment, a processing
    /// instruction or a document type is put on a new line indented two spaces for each open
    /// element, and an end tag too when its element has content; but not right at the start,
    /// and not in an element that has text (mixed content), nor in anything inside it, until that
    /// element ends. A suppress-indentation element counts as one with text.
    /// </remarks>
    /// <param name="output">The serialized result.</param>
    /// <param name="suppressIndentation">Elements whose content is not indented.</param>
    /// <param name="xhtml">
    /// True for the XHTML method, whose empty elements keep the space before <c>/&gt;</c>
    /// (<c>&lt;br /&gt;</c>, for HTML user agents); the XML method writes <c>&lt;e/&gt;</c>, as
    /// it does unindented and as Saxon does.
    /// </param>
    /// <param name="indentStyle">The layout: <c>phx:indent-style</c> (xslt#499).</param>
    /// <param name="html5">The xhtml method with an html-version of 5.0 or more given: the saxon-he-10 layout writes void elements <c>&lt;br/&gt;</c>.</param>
    internal static string ApplyXmlIndentation(string output, HashSet<QName>? suppressIndentation = null, bool xhtml = false,
        IndentStyle indentStyle = IndentStyle.Default, bool html5 = false)
    {
        // The XML declaration is written as it is, then a newline, and the rest is read from
        // after it and the line ends that follow it. The text is not copied to do so: the
        // whole result copied once more for each step cost more than the indentation did.
        var bodyStart = 0;
        var declLength = 0;
        if (output.StartsWith("<?xml", StringComparison.Ordinal))
        {
            var declEnd = output.IndexOf("?>", StringComparison.Ordinal);
            if (declEnd >= 0)
            {
                declLength = declEnd + 2;
                bodyStart = declLength;
                while (bodyStart < output.Length && output[bodyStart] is '\r' or '\n')
                    bodyStart++;
            }
        }

        // Not sized up front: a StringBuilder grows by adding chunks of its own, each small, where
        // one buffer of the whole result is a single large-object-heap array, which only a full
        // collection frees. Sized for the result, it raised the committed heap of an indented
        // 1.4 MB result by 12 MB (#401, the GA.EMS Schematron compile).
        var buffer = new StringBuilder();
        if (declLength > 0)
        {
            buffer.Append(output, 0, declLength);
            // Saxon-HE 10 writes the xhtml method's root element on the line of the declaration (xslt#499).
            if (!(indentStyle == IndentStyle.SaxonHe10 && xhtml))
                buffer.Append('\n');
        }
        var sw = new System.IO.StringWriter(buffer, CultureInfo.InvariantCulture);
        try
        {
            var input = new System.IO.StringReader(output);
            for (var skip = bodyStart; skip > 0; skip--)
                input.Read();
            using var reader = XmlReader.Create(input, XmlIndenter.ReaderSettings(streamed: false));
            using var xw = XmlWriter.Create(sw, XmlIndenter.WriterSettings(streamed: false));
            PhoenixmlDb.XQuery.IXmlIndenter indenter = indentStyle == IndentStyle.SaxonHe10
                ? XmlIndenter.SaxonLayout(xw, buffer, suppressIndentation, xhtml, html5)
                : new XmlIndenter(xw, buffer, suppressIndentation, xhtml, html5);
            while (reader.Read())
                indenter.Node(reader, XmlIndenter.HasValue(reader.NodeType) ? reader.Value : null);
            indenter.End();
        }
        catch (XmlException)
        {
            // If the output isn't well-formed XML (e.g., multiple root elements or fragments),
            // fall back to the unindented output rather than crashing
            return output;
        }
        return buffer.ToString();
    }

    /// <summary>
    /// Private-use sentinels bracketing a character-map replacement string so that a
    /// later Unicode-normalization pass leaves the replacement untouched
    /// (character-map-025/028: "characters produced by a character map are immune to
    /// Unicode normalization"). Only emitted when <c>protectMappedOutput</c> is set,
    /// i.e. when a normalization-form is in effect; stripped by
    /// <see cref="NormalizeExceptMappedRegions"/>.
    /// </summary>
    private const char MapGuardStart = '\uE000';
    private const char MapGuardEnd = '\uE001';

    private string ApplyCharacterMaps(string output, List<QName> useCharacterMaps, OutputMethod method = OutputMethod.Xml, bool protectMappedOutput = false, Dictionary<QName, XsltCharacterMap>? charMaps = null)
    {
        // Character maps resolve in the declaring package's registry (package-local per
        // XSLT 3.0 §3.6.7); callers pass the used package's map when applicable.
        charMaps ??= _stylesheet.CharacterMaps;
        // Collect character mappings from referenced maps in declaration order.
        // Later maps in the list override earlier ones (XSLT 3.0 §25.1). Keyed by Unicode
        // code point so astral characters participate (character-map-007/010).
        var allMappings = new Dictionary<int, string>();
        var visited = new HashSet<QName>();
        foreach (var mapName in useCharacterMaps)
        {
            if (charMaps.TryGetValue(mapName, out var map))
                CollectCharacterMappings(map, allMappings, visited, charMaps);
        }

        if (allMappings.Count == 0)
            return output;
        var sb = new StringBuilder(output.Length);
        var inTag = false;
        var inCdata = false;
        var inAttrValue = false;
        var attrQuote = '"';
        var mapThisAttr = true;
        var isHtmlLike = method is OutputMethod.Html or OutputMethod.Xhtml;
        var attrNameToken = new StringBuilder();

        void EmitReplacement(string replacement)
        {
            if (protectMappedOutput)
            {
                sb.Append(MapGuardStart).Append(replacement).Append(MapGuardEnd);
            }
            else
            {
                sb.Append(replacement);
            }
        }

        for (var i = 0; i < output.Length; i++)
        {
            var c = output[i];
            // Track CDATA sections — character maps do not apply inside CDATA
            if (!inTag && i + 8 < output.Length && output[i] == '<' && output[i + 1] == '!' &&
                output[i + 2] == '[' && output[i + 3] == 'C' && output[i + 4] == 'D' &&
                output[i + 5] == 'A' && output[i + 6] == 'T' && output[i + 7] == 'A' &&
                output[i + 8] == '[')
            {
                inCdata = true;
                sb.Append(c);
                continue;
            }
            if (inCdata)
            {
                if (i + 2 < output.Length && c == ']' && output[i + 1] == ']' && output[i + 2] == '>')
                {
                    sb.Append("]]>");
                    i += 2;
                    inCdata = false;
                }
                else
                {
                    sb.Append(c);
                }
                continue;
            }
            // Track XML tags. Character maps do not apply to markup delimiters, element
            // names, or attribute names — but per XSLT 3.0 §20 they DO apply to attribute
            // VALUES (as well as text content). Track attribute-value regions inside a tag.
            if (c == '<' && !inTag)
            {
                inTag = true;
                attrNameToken.Clear();
                sb.Append(c);
                continue;
            }
            if (inTag)
            {
                if (inAttrValue)
                {
                    if (c == attrQuote)
                    {
                        inAttrValue = false;
                        sb.Append(c);
                    }
                    else if (mapThisAttr && TryMapLogicalChar(output, ref i, allMappings, out var attrRepl))
                    {
                        EmitReplacement(attrRepl);
                    }
                    else
                    {
                        sb.Append(c);
                    }
                    continue;
                }
                if (c == '>')
                {
                    inTag = false;
                    attrNameToken.Clear();
                    sb.Append(c);
                    continue;
                }
                if (c == '"' || c == '\'')
                {
                    inAttrValue = true;
                    attrQuote = c;
                    // Character maps apply to attribute VALUES, except URI-valued attributes
                    // in HTML/XHTML output where escape-uri-attributes escaping applies instead
                    // (character-map-009). Names are accumulated in attrNameToken up to '='.
                    var attrName = attrNameToken.ToString();
                    mapThisAttr = !(isHtmlLike && HtmlUriAttributes.Contains(attrName));
                    attrNameToken.Clear();
                    sb.Append(c);
                    continue;
                }
                if (char.IsWhiteSpace(c))
                {
                    attrNameToken.Clear();
                }
                else if (c != '=' && c != '/')
                {
                    attrNameToken.Append(c);
                }
                sb.Append(c);
                continue;
            }
            // Apply character map to text content
            if (TryMapLogicalChar(output, ref i, allMappings, out var replacement))
                EmitReplacement(replacement);
            else
                sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// At position <paramref name="i"/> in the already-escaped serialized string, determine
    /// the <em>logical source character</em> (the character as it appeared in the result
    /// tree, before XML escaping) and look it up in <paramref name="mappings"/>. This lets
    /// character maps key on the original character even though the serializer has already
    /// turned it into an entity reference — character maps are, per the serialization spec,
    /// applied to the pre-escaped characters, and their replacement is emitted verbatim
    /// (character-map-023/026). The logical character may be:
    /// <list type="bullet">
    /// <item>a predefined or numeric entity reference (<c>&amp;lt;</c>, <c>&amp;#100000;</c>, …)</item>
    /// <item>an astral character encoded as a UTF-16 surrogate pair (character-map-007)</item>
    /// <item>an ordinary BMP character</item>
    /// </list>
    /// On a hit, <paramref name="i"/> is advanced to the last consumed code unit (the caller's
    /// loop increment steps past it) and the replacement is returned. On a miss, <paramref name="i"/>
    /// is left unchanged so the caller emits the single code unit verbatim.
    /// </summary>
    private static bool TryMapLogicalChar(string s, ref int i, Dictionary<int, string> mappings, out string replacement)
    {
        var c = s[i];
        // Entity reference: decode to its code point for the lookup, but only consume it
        // (advance i to the ';') when a mapping actually fires. A miss leaves the '&' to be
        // emitted verbatim and the remaining entity characters handled on later iterations.
        if (c == '&')
        {
            var semi = s.IndexOf(';', i + 1);
            if (semi > i && semi - i <= 10 && TryDecodeEntity(s, i, semi, out var entityCp)
                && mappings.TryGetValue(entityCp, out var entityRep))
            {
                i = semi;
                replacement = entityRep;
                return true;
            }
        }
        // Astral character as a surrogate pair.
        else if (char.IsHighSurrogate(c) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
        {
            var cp = char.ConvertToUtf32(c, s[i + 1]);
            if (mappings.TryGetValue(cp, out var astralRep))
            {
                i++; // consume the low surrogate; caller's loop steps past it
                replacement = astralRep;
                return true;
            }
        }
        // Ordinary BMP character.
        else if (mappings.TryGetValue(c, out var bmpRep))
        {
            replacement = bmpRep;
            return true;
        }

        replacement = string.Empty;
        return false;
    }

    /// <summary>
    /// Decodes the entity reference occupying <c>s[start..end]</c> (where <c>s[start]=='&amp;'</c>
    /// and <c>s[end]==';'</c>) to its Unicode code point. Handles the five predefined XML
    /// entities and decimal / hexadecimal numeric character references. Returns false for
    /// anything else.
    /// </summary>
    private static bool TryDecodeEntity(string s, int start, int end, out int codePoint)
    {
        codePoint = 0;
        var inner = s.AsSpan(start + 1, end - start - 1);
        if (inner.Length == 0)
            return false;
        if (inner[0] == '#')
        {
            if (inner.Length >= 2 && (inner[1] == 'x' || inner[1] == 'X'))
                return int.TryParse(inner[2..], System.Globalization.NumberStyles.HexNumber,
                    CultureInfo.InvariantCulture, out codePoint) && codePoint > 0;
            return int.TryParse(inner, System.Globalization.NumberStyles.None,
                CultureInfo.InvariantCulture, out codePoint) && codePoint > 0;
        }
        switch (inner)
        {
            case "amp": codePoint = '&'; return true;
            case "lt": codePoint = '<'; return true;
            case "gt": codePoint = '>'; return true;
            case "quot": codePoint = '"'; return true;
            case "apos": codePoint = '\''; return true;
            default: return false;
        }
    }

    /// <summary>
    /// Applies Unicode normalization to <paramref name="output"/> while leaving character-map
    /// replacement regions — bracketed by <see cref="MapGuardStart"/>/<see cref="MapGuardEnd"/> —
    /// untouched, then strips the guards. Characters produced by a character map are immune to
    /// normalization (character-map-025/028).
    /// </summary>
    /// <summary>
    /// Applies Unicode normalization to the CHARACTER DATA of a serialized result — text nodes,
    /// attribute values and CDATA content — leaving element and attribute names, and all other
    /// markup, untouched.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This used to normalize the entire serialized string, which rewrote NAMES too. With
    /// <c>normalization-form="NFD"</c> an attribute written <c>üss="üß"</c> in the source came
    /// out as
    /// </para>
    /// <code>
    /// u&#x308;ss="u&amp;#776;ß"      (name decomposed as well as the value)
    /// </code>
    /// <para>
    /// where W3C normalize-unicode-011/013/015/016 require the name to stay <c>üss</c>. A name is
    /// an identity compared by code point, so normalizing it silently renames the attribute and
    /// the document no longer says what it said.
    /// </para>
    /// <para>
    /// The walk mirrors <see cref="EscapeUnrepresentableCharacters"/>, which already had to make
    /// exactly this content-versus-markup distinction; keeping the two the same shape means a
    /// fix to the notion of "content" lands in both.
    /// </para>
    /// </remarks>
    private static string NormalizeContentRegions(string output, System.Text.NormalizationForm form)
    {
        var sb = new StringBuilder(output.Length);
        var content = new StringBuilder();

        void FlushContent()
        {
            if (content.Length == 0) return;
            sb.Append(content.ToString().Normalize(form));
            content.Clear();
        }

        var inTag = false;
        var inAttrValue = false;
        var attrQuote = '"';

        for (var i = 0; i < output.Length; i++)
        {
            var c = output[i];

            // Character-map replacement regions are immune, as before: guards bracket text the
            // user asked for verbatim, and the guards themselves are dropped.
            if (c == MapGuardStart)
            {
                FlushContent();
                var close = output.IndexOf(MapGuardEnd, i + 1);
                if (close < 0)
                {
                    sb.Append(output.AsSpan(i + 1));   // unbalanced (should not happen)
                    return sb.ToString();
                }
                sb.Append(output.AsSpan(i + 1, close - i - 1));
                i = close;
                continue;
            }

            if (inTag)
            {
                if (inAttrValue)
                {
                    if (c == attrQuote) { FlushContent(); inAttrValue = false; sb.Append(c); continue; }
                    content.Append(c);          // attribute value IS character data
                    continue;
                }
                if (c == '>') { inTag = false; sb.Append(c); continue; }
                if (c is '"' or '\'') { inAttrValue = true; attrQuote = c; sb.Append(c); continue; }
                sb.Append(c);                   // element/attribute name and other markup
                continue;
            }

            if (c == '<')
            {
                // CDATA content is character data and is normalized; the delimiters are not.
                const string cdataOpen = "<![CDATA[";
                if (string.CompareOrdinal(output, i, cdataOpen, 0, cdataOpen.Length) == 0)
                {
                    FlushContent();
                    sb.Append(cdataOpen);
                    var contentStart = i + cdataOpen.Length;
                    var close = output.IndexOf("]]>", contentStart, StringComparison.Ordinal);
                    if (close < 0)
                    {
                        sb.Append(output.AsSpan(contentStart).ToString().Normalize(form));
                        return sb.ToString();
                    }
                    sb.Append(output.AsSpan(contentStart, close - contentStart).ToString().Normalize(form));
                    sb.Append("]]>");
                    i = close + 2;
                    continue;
                }
                FlushContent();
                inTag = true;
                sb.Append(c);
                continue;
            }

            content.Append(c);                  // text node
        }

        FlushContent();
        return sb.ToString();
    }

    private static string NormalizeExceptMappedRegions(string output, System.Text.NormalizationForm form)
    {
        if (output.IndexOf(MapGuardStart, StringComparison.Ordinal) < 0)
            return output.Normalize(form);

        var sb = new StringBuilder(output.Length);
        var segStart = 0;
        for (var i = 0; i < output.Length; i++)
        {
            if (output[i] == MapGuardStart)
            {
                if (i > segStart)
                    sb.Append(output.Substring(segStart, i - segStart).Normalize(form));
                var close = output.IndexOf(MapGuardEnd, i + 1);
                if (close < 0)
                {
                    // Unbalanced guard (should not happen) — emit the remainder verbatim.
                    sb.Append(output.AsSpan(i + 1));
                    return sb.ToString();
                }
                sb.Append(output.AsSpan(i + 1, close - i - 1)); // mapped region: immune, guards dropped
                i = close;
                segStart = close + 1;
            }
        }
        if (segStart < output.Length)
            sb.Append(output.Substring(segStart).Normalize(form));
        return sb.ToString();
    }

    /// <summary>
    /// Replaces characters that the declared output <paramref name="encodingName"/> cannot
    /// represent with decimal numeric character references, in text and attribute-value content
    /// only (never in element/attribute names or other markup). Handles astral characters
    /// (surrogate pairs) as a single code point (character-map-010 att3). No-op when the encoding
    /// can represent all of Unicode (UTF-8/16/32) or is unknown.
    /// </summary>
    private static string EscapeUnrepresentableCharacters(string output, string encodingName)
    {
        System.Text.Encoding enc;
        try { enc = System.Text.Encoding.GetEncoding(encodingName); }
        catch (ArgumentException) { return output; }
        // UTF encodings represent all of Unicode — nothing to escape.
        if (enc.CodePage is 65001 or 1200 or 1201 or 12000 or 12001)
            return output;

        var sb = new StringBuilder(output.Length);
        var inTag = false;
        var inAttrValue = false;
        var attrQuote = '"';
        var changed = false;
        for (var i = 0; i < output.Length; i++)
        {
            var c = output[i];
            if (inTag)
            {
                if (inAttrValue)
                {
                    if (c == attrQuote) { inAttrValue = false; sb.Append(c); continue; }
                }
                else
                {
                    if (c == '>') { inTag = false; sb.Append(c); continue; }
                    if (c == '"' || c == '\'') { inAttrValue = true; attrQuote = c; sb.Append(c); continue; }
                    // Element/attribute names and other in-tag markup: leave verbatim.
                    sb.Append(c);
                    continue;
                }
                // fall through: attribute-value content is escaped like text
            }
            else if (c == '<')
            {
                // A CDATA section is literal: an unrepresentable character inside it cannot be
                // written as-is, so the section splits around it and the character is emitted as
                // a numeric character reference OUTSIDE the CDATA — e.g.
                // "<![CDATA[foo ]]>&#170;<![CDATA[ bar]]>" (W3C Serialization 4.0 §7.2;
                // mirrors PhoenixmlDb.XQuery's WriteCDataEncodingAware). Any other "<" is markup.
                const string cdataOpen = "<![CDATA[";
                if (string.CompareOrdinal(output, i, cdataOpen, 0, cdataOpen.Length) == 0)
                {
                    var contentStart = i + cdataOpen.Length;
                    var close = output.IndexOf("]]>", contentStart, StringComparison.Ordinal);
                    if (close < 0) close = output.Length; // malformed; treat rest as content
                    if (SplitCdataForEncoding(output, contentStart, close, enc, sb))
                        changed = true;
                    // Skip past the closing "]]>" (or to end when unterminated).
                    i = close < output.Length ? close + 2 : output.Length - 1;
                    continue;
                }
                inTag = true;
                sb.Append(c);
                continue;
            }

            // Content region (text node or attribute value): NCR-escape unrepresentable chars.
            int codePoint;
            var consumedLow = false;
            if (char.IsHighSurrogate(c) && i + 1 < output.Length && char.IsLowSurrogate(output[i + 1]))
            {
                codePoint = char.ConvertToUtf32(c, output[i + 1]);
                consumedLow = true;
            }
            else
            {
                codePoint = c;
            }

            if (codePoint > 0x7F && !IsEncodable(codePoint, enc))
            {
                sb.Append("&#").Append(codePoint.ToString(CultureInfo.InvariantCulture)).Append(';');
                if (consumedLow) i++;
                changed = true;
            }
            else
            {
                sb.Append(c);
                if (consumedLow) { sb.Append(output[i + 1]); i++; }
            }
        }
        return changed ? sb.ToString() : output;
    }

    /// <summary>
    /// Re-serializes the CDATA content <c>output[contentStart..contentEnd)</c> into
    /// <paramref name="sb"/>, keeping representable characters inside <c>&lt;![CDATA[…]]&gt;</c> runs
    /// and emitting each character the target encoding cannot represent as a decimal numeric
    /// character reference OUTSIDE the section (the section splits around it). Astral characters
    /// (surrogate pairs) are handled as a single code point. Returns true if any character was
    /// split out (i.e. the output differs from a single verbatim CDATA run).
    /// </summary>
    private static bool SplitCdataForEncoding(string output, int contentStart, int contentEnd,
        System.Text.Encoding enc, StringBuilder sb)
    {
        // Preserve a genuinely-empty CDATA section verbatim (nothing to split).
        if (contentStart >= contentEnd)
        {
            sb.Append("<![CDATA[]]>");
            return false;
        }
        var run = new StringBuilder();
        var changed = false;
        void FlushRun()
        {
            if (run.Length == 0) return;
            sb.Append("<![CDATA[").Append(run).Append("]]>");
            run.Clear();
        }
        for (var i = contentStart; i < contentEnd; i++)
        {
            var c = output[i];
            int codePoint;
            var consumedLow = false;
            if (char.IsHighSurrogate(c) && i + 1 < contentEnd && char.IsLowSurrogate(output[i + 1]))
            {
                codePoint = char.ConvertToUtf32(c, output[i + 1]);
                consumedLow = true;
            }
            else
            {
                codePoint = c;
            }

            if (codePoint > 0x7F && !IsEncodable(codePoint, enc))
            {
                FlushRun();
                sb.Append("&#").Append(codePoint.ToString(CultureInfo.InvariantCulture)).Append(';');
                if (consumedLow) i++;
                changed = true;
            }
            else
            {
                run.Append(c);
                if (consumedLow) { run.Append(output[i + 1]); i++; }
            }
        }
        FlushRun();
        return changed;
    }

    /// <summary>Returns true if <paramref name="codePoint"/> round-trips through
    /// <paramref name="enc"/> without loss (mirrors PhoenixmlDb.XQuery's IsEncodable).</summary>
    private static bool IsEncodable(int codePoint, System.Text.Encoding enc)
    {
        var s = char.ConvertFromUtf32(codePoint);
        try { return enc.GetString(enc.GetBytes(s)) == s; }
        catch (System.Text.EncoderFallbackException) { return false; }
    }

    private void CollectCharacterMappings(XsltCharacterMap map, Dictionary<int, string> target, HashSet<QName> visited, Dictionary<QName, XsltCharacterMap>? charMaps = null)
    {
        charMaps ??= _stylesheet.CharacterMaps;
        if (!visited.Add(map.Name))
            return;

        // First apply referenced character maps (resolved in the same package registry)
        foreach (var refName in map.UseCharacterMaps)
        {
            if (charMaps.TryGetValue(refName, out var refMap))
                CollectCharacterMappings(refMap, target, visited, charMaps);
        }

        // Then apply this map's own mappings (later declarations override earlier ones)
        foreach (var (ch, replacement) in map.Mappings)
        {
            target[ch] = replacement;
        }
    }

    /// <summary>
    /// True when <paramref name="elem"/> carries its own explicit xml:base attribute.
    /// Used by the base-uri-046 fixup to distinguish a copy that keeps a relative xml:base
    /// (whose base must be resolved against the construction base) from a plain source copy
    /// (whose base is its preserved CopySourceBaseUri).
    /// </summary>
    private static bool ElementHasExplicitXmlBaseAttr(XdmInMemoryStore nodeStore, XdmElement elem)
    {
        foreach (var attrId in elem.Attributes)
        {
            if (nodeStore.GetNode(attrId) is Xdm.Nodes.XdmAttribute attr
                && attr.Namespace == NamespaceId.Xml && attr.LocalName == "base")
                return true;
        }
        return false;
    }

    /// <summary>
    /// Initializes global parameters and variables in dependency order.
    /// This ensures that if param $x references $y, then $y is initialized first.
    /// Also handles transitive dependencies through function calls.
    /// </summary>
    /// <summary>
    /// Decides whether an error raised while eagerly initializing a global variable may be
    /// deferred to the point of reference.
    /// </summary>
    /// <remarks>
    /// XSLT 3.0 §2.3.2 (Priming a Stylesheet) addresses this case directly: "If the
    /// initialization of any global variables or parameter depends on the context item, a
    /// dynamic error can occur if the context item is absent. It is implementation-defined
    /// whether this error occurs during priming of the stylesheet or subsequently when the
    /// variable is referenced; and it is implementation-defined whether the error occurs at
    /// all if the variable or parameter is never referenced." Deferring is therefore a choice,
    /// not a correction — but it is the choice Saxon makes, and real stylesheets rely on it.
    /// Priming eagerly would otherwise turn an unevaluatable declaration in an
    /// *imported* module into a fatal error for stylesheets that never reference it — the
    /// common case being <c>&lt;xsl:variable select="/"/&gt;</c> in a module imported by a
    /// stylesheet invoked with an initial template and no source document (XSpec's generated
    /// test stylesheets import the stylesheet under test and run it via a named template).
    /// Static errors are excluded: they are signalled whether or not the variable is used.
    /// </remarks>
    private static bool IsDeferrableGlobalError(Exception ex)
    {
        var code = ex switch
        {
            XsltException xe => xe.ErrorCode,
            PhoenixmlDb.XQuery.Execution.XQueryRuntimeException qe => qe.ErrorCode,
            _ => null,
        };
        if (string.IsNullOrEmpty(code))
            return false;
        // Circularity is detected by the dependency analysis rather than by evaluation, so
        // deferring it would lose the diagnostic rather than postpone it.
        if (code == "XTDE0640")
            return false;
        return !(code.StartsWith("XTSE", StringComparison.Ordinal)
            || code.StartsWith("XPST", StringComparison.Ordinal)
            || code.StartsWith("XQST", StringComparison.Ordinal));
    }

    /// <summary>
    /// Binds externally-supplied parameter values over the stylesheet's globals.
    /// </summary>
    /// <remarks>
    /// Only an <c>xsl:param</c> may be overridden this way. A name the stylesheet declares as a
    /// global <c>xsl:variable</c> is not a parameter at all, so a supplied value for it must have
    /// no effect (XSLT 3.0 §9.5) — the variable keeps its computed value.
    ///
    /// <para>
    /// These four call sites previously wrote EVERY supplied name straight into the global scope,
    /// so a caller could silently replace a variable's value with one of a different type, or
    /// with nothing. It stayed invisible for as long as fn:transform's stylesheet-params were not
    /// delivered at all. The moment they were, XSpec's global-override suite — whose entire
    /// purpose is asserting that an x:param never overrides an xsl:variable — stopped completing:
    /// the empty value it deliberately supplies replaced a variable declared as="xs:string",
    /// and the template returning it raised XTTE0505.
    /// </para>
    ///
    /// <para>
    /// Declared parameters are applied here rather than skipped, because
    /// InitializeGlobalsInDependencyOrderAsync only binds the ones it evaluates; this pass is
    /// what guarantees a supplied value wins over a default regardless of evaluation order.
    /// </para>
    /// </remarks>
    /// <summary>
    /// The reserved name the initial match selection is bound to when it is supplied as a value.
    /// Namespaced so it cannot collide with a stylesheet's own global.
    /// </summary>
    private static readonly QName InitialMatchSelectionVariable =
        new(QNameNamespaces.InternedIdFor("urn:x-phoenixml:internal"), "initial-match-selection");

    /// <summary>
    /// Produces the select expression for an initial-mode apply-templates, binding the supplied
    /// sequence first when the selection arrived as a value rather than as an expression.
    /// </summary>
    private static XQueryExpression BuildInitialModeSelectExpression(
        DefaultXsltExecutionContext context, XsltTransformOptions options)
    {
        if (options.InitialModeSelectValue != null)
        {
            // Bind, then reference. Applying templates to the sequence through an ordinary
            // variable reference keeps the real apply-templates semantics — position(), last()
            // and sorting all see the whole selection — which iterating item by item here
            // would quietly lose.
            context.GlobalVariables[InitialMatchSelectionVariable] = context.ImportEntryValue(options.InitialModeSelectValue);
            return new VariableReference { Name = InitialMatchSelectionVariable };
        }
        return new XQuery.Parser.XQueryParserFacade { AllowNamespaceAxis = true }
            .Parse(options.InitialModeSelect!);
    }

    private void BindExternalParameters(DefaultXsltExecutionContext context, XsltTransformOptions options)
    {
        if (options.InitialParameters.Count == 0)
            return;

        // The effective declaration of each global (the one global initialization uses: the highest
        // import precedence wins): a supplied value is converted to the parameter's type and checked
        // once (BoundExternalParameter), so binding and the global initialization read one value.
        var effective = new List<GlobalDeclaration>();
        CollectGlobalDeclarations(_stylesheet, effective, new HashSet<QName>());
        var effectiveParams = new Dictionary<QName, GlobalDeclaration>();
        foreach (var global in effective)
            if (global.IsParam)
                effectiveParams[global.Name] = global;

        var paramNames = new HashSet<QName>();
        foreach (var p in _stylesheet.Parameters)
            paramNames.Add(p.Name);

        // A name declared BOTH ways keeps the parameter's meaning: CollectGlobalDeclarations
        // adds parameters first and lets the first declaration of a name win.
        var variableOnly = new HashSet<QName>();
        foreach (var v in _stylesheet.Variables)
            if (!paramNames.Contains(v.Name))
                variableOnly.Add(v.Name);

        foreach (var (name, value) in options.InitialParameters)
        {
            if (variableOnly.Contains(name))
                continue;
            // A node handed in from another engine is imported into this store (ExternalParameterValue).
            context.GlobalVariables[name] = effectiveParams.TryGetValue(name, out var declaration)
                ? context.BoundExternalParameter(name, value, declaration.As)
                : context.ExternalParameterValue(name, value);
        }
    }

    private async Task InitializeGlobalsInDependencyOrderAsync(
        DefaultXsltExecutionContext context,
        StringBuilder outputBuilder)
    {
        // Collect all global declarations (including from imports)
        var globals = new List<GlobalDeclaration>();
        var seenNames = new HashSet<QName>();
        CollectGlobalDeclarations(_stylesheet, globals, seenNames);
        FixStaticValuesThatReadNonStaticGlobals(globals);

        // Build dependency graph: which globals does each global depend on?
        var globalNames = new HashSet<QName>(globals.Select(g => g.Name));
        var dependencies = new Dictionary<QName, HashSet<QName>>();
        var functionDeps = BuildFunctionDependencies();

        // Globals whose select/content references an abstract variable of a used package
        // (a variable with no concrete definition). Such a global cannot be evaluated
        // eagerly without error, and per XSLT lazy global evaluation it must not be
        // evaluated at all unless actually referenced — at which point evaluating an
        // abstract component is XTDE3052 (accept-042/043a: unreferenced proxy = no error;
        // accept-043b: referenced proxy = XTDE3052).
        var abstractVarNames = _stylesheet.AbstractVariableNames;
        var deferredAbstractGlobals = new Dictionary<QName, QName>(); // global -> abstract var it depends on

        foreach (var global in globals)
        {
            var deps = new HashSet<QName>();

            // Collect direct variable references
            if (global.Select != null)
            {
                var collector = new DependencyCollector();
                collector.Walk(global.Select);

                // Add direct variable dependencies (only those that are globals)
                foreach (var varRef in collector.VariableRefs)
                {
                    // ResolveGlobalRef, not a bare Contains: the reference comes from the XPath
                    // parser and the declaration from the stylesheet parser, so their QNames can
                    // carry different interned NamespaceIds for the same URI. A miss here is
                    // silent and does real damage — the dependency is simply not recorded, the
                    // topological sort never orders the two, and a forward-declared global is
                    // evaluated before the one it selects from.
                    var resolvedRef = ResolveGlobalRef(varRef, globalNames);
                    if (resolvedRef is { } gname)
                        deps.Add(gname);
                    else if (abstractVarNames.Contains(varRef) && !deferredAbstractGlobals.ContainsKey(global.Name))
                        deferredAbstractGlobals[global.Name] = varRef;
                }

                // Add transitive dependencies through function calls
                AddTransitiveFunctionDependencies(collector.FunctionRefs, functionDeps, globalNames, deps);
            }

            // Also analyze Content for dependencies (xsl:value-of, etc.)
            if (global.Content != null)
            {
                var collector = new DependencyCollector();
                foreach (var instruction in global.Content.Instructions)
                {
                    CollectInstructionDependencies(instruction, collector);
                }

                // Add direct variable dependencies
                foreach (var varRef in collector.VariableRefs)
                {
                    if (ResolveGlobalRef(varRef, globalNames) is { } resolvedContentRef)
                    {
                        deps.Add(resolvedContentRef);
                    }
                    else if (globalNames.Contains(varRef))
                        deps.Add(varRef);
                    else if (abstractVarNames.Contains(varRef) && !deferredAbstractGlobals.ContainsKey(global.Name))
                        deferredAbstractGlobals[global.Name] = varRef;
                }

                // Add transitive dependencies through function calls
                AddTransitiveFunctionDependencies(collector.FunctionRefs, functionDeps, globalNames, deps);
            }

            dependencies[global.Name] = deps;
        }

        // Topologically sort globals
        var sorted = TopologicalSort(globals, dependencies);

        // Collect externally-supplied parameter names so we can skip evaluating their defaults.
        // External params must be bound first so that global variables depending on them see the
        // supplied values rather than the stylesheet defaults.
        var externalParams = context._options.InitialParameters;

        // Pre-populate pending globals map for lazy evaluation.
        // When a global variable's select expression references another global that hasn't been
        // initialized yet (and wasn't detected by the dependency analysis), GetVariable can
        // trigger lazy initialization instead of throwing "not bound".
        context._pendingGlobals = new Dictionary<QName, GlobalDeclaration>();
        foreach (var global in sorted)
            context._pendingGlobals[global.Name] = global;

        // Bind globals that reference an abstract variable to a deferred value that throws
        // XTDE3052 only when actually accessed. Skipping their eager evaluation keeps an
        // unreferenced public proxy over an abstract variable from failing at load time
        // (accept-042/043a), while a genuine reference surfaces XTDE3052 (accept-043b).
        foreach (var (globalName, abstractVar) in deferredAbstractGlobals)
        {
            var capturedAbstract = abstractVar;
            context.GlobalVariables[globalName] = new LazyValue(() =>
                throw new XsltException(
                    $"XTDE3052: Cannot evaluate abstract variable ${capturedAbstract.LocalName} " +
                    "(no concrete definition was supplied by the using package)"));
            context._pendingGlobals.Remove(globalName);
        }

        // Initialize in dependency order
        foreach (var global in sorted)
        {
            if (deferredAbstractGlobals.ContainsKey(global.Name))
                continue; // bound above as a deferred XTDE3052 value
            // A global leaves the pending map when its evaluation STARTS, not when it ends.
            // Two defects came from treating membership as "not yet bound":
            //   - a global already initialized on demand (GetVariable → InitializePendingGlobalAsync,
            //     for a dependency the static analysis missed) was evaluated AGAIN here and
            //     rebound — a second node identity, side effects twice: $a is $b was false for
            //     <xsl:variable name="a" select="f:get()"/> where f:get returns $b;
            //   - while evaluated here it still read as pending, so a reference to it re-entered
            //     initialization instead of reaching the XTDE0640 circularity check.
            // One whose on-demand evaluation failed (not bound) is evaluated again, so its own
            // error surfaces rather than "not defined".
            var wasPending = context._pendingGlobals.Remove(global.Name);
            if (!wasPending && context.GlobalVariables.ContainsKey(global.Name))
                continue;
            // Push per-element version for backwards-compatible mode propagation
            if (global.Version != null)
                context.PushVersion(global.Version);
            // Push the global declaration's own module URI as the static base URI so
            // static-base-uri() inside the global's select/body returns the module that
            // declared it, not the principal stylesheet. (XSLT 3.0 §5.4.2 / fn:static-base-uri.)
            // Without this, a global xsl:variable in modules/x.xsl saw the principal
            // stylesheet's URI, causing resolve-uri('templates.xml', sbu) to look one
            // directory above the module — Martin's Docbook templates.xml report.
            var globalSbu = XsltTransformEngine.UriString(global.BaseUri);
            if (globalSbu != null)
                context.PushStaticBaseUri(globalSbu);
            // Report this global's owning package as the current component package while it is
            // evaluated so an intra-package reference to a private sibling global resolves
            // (private-across-boundary enforcement in GetVariable). null for the principal.
            // Set BEFORE binding $xsl:original: that binding evaluates the OVERRIDDEN original,
            // whose select may reference a private sibling of the same (used) package
            // (override-v-001/003/004).
            var savedGlobalPkg = context._currentGlobalPackage;
            context._currentGlobalPackage = global.PackageStylesheet;
            var absentFocus = PushLibraryGlobalFocus(context, global);
            // The current output URI is absent while a global variable or parameter is evaluated
            // (XSLT 3.0 §25.3); it was the base output URI (xslt#561).
            var savedOutputUri = context.ClearCurrentOutputUri();
            // If this global is an overriding xsl:variable that references $xsl:original,
            // evaluate the overridden variable and bind $xsl:original for its select/content.
            bool xslOrigScopePushed;
            try
            {
                xslOrigScopePushed = await context.TryPushXslOriginalVariableBindingAsync(global, outputBuilder).ConfigureAwait(false);
            }
            catch
            {
                context.RestoreCurrentOutputUri(savedOutputUri);
                throw;
            }
            try
            {
            // If this is a param with an externally-supplied value, use that instead of the default
            if (global.IsParam && externalParams.TryGetValue(global.Name, out var suppliedValue))
            {
                // Converted to the declared type and checked once (BoundExternalParameter, XSLT 3.0 §9.5).
                context.GlobalVariables[global.Name] = context.BoundExternalParameter(global.Name, suppliedValue, global.As);
            }
            else if (global.Select != null)
            {
                context._globalsBeingEvaluated.Add(global.Name);
                try
                {
                    var value = global.FixedStaticValue
                        ?? await context.EvaluateAsync(global.Select).ConfigureAwait(false);
                    context.CheckKindTestTypes(value, global.As, global.Name);
                    var bound = context.CastToDeclaredSchemaType(
                        DefaultXsltExecutionContext.CoerceGlobalSelectValue(value, global.As), global.As);
                    context.CheckGlobalSelectValue(bound, global.As, global.Name, global.IsParam);
                    context.GlobalVariables[global.Name] = bound;
                }
                finally { context._globalsBeingEvaluated.Remove(global.Name); }
            }
            else if (global.Content != null)
            {
                context._globalsBeingEvaluated.Add(global.Name);
                try
                {
                // Check if this is a sequence type that needs accumulator.
                // Include element() and attribute() types regardless of occurrence — and
                // regardless of whether the type was named (element(foo)) or unconstrained
                // (element()) — since they need proper XDM node creation via the sequence
                // accumulator. The earlier `ElementName == null` guard skipped the accumulator
                // path for *named* element types, which then fell to the no-as RTF path and
                // bound the variable to a ResultTreeFragment (a document wrapper). Downstream
                // path steps like `$locale/l:group` then saw a document-node and looked for
                // `l:group` children of the document — which there are none of, so the lookup
                // returned the empty sequence. Found in Docbook chunk-cleanup name-style
                // localization (`as="element(l:l10n)"` global).
                // Comment and ProcessingInstruction belong here for the same reason Element and
                // Attribute do: without them isSequenceType is false, the sequence-collection
                // path below is skipped entirely, and the body falls through to the legacy route
                // that yields a DOCUMENT wrapping the node instead of the node itself:
                //
                //   <xsl:variable as="comment()" name="c"><xsl:comment>ct</xsl:comment></...>
                //   $c instance of comment()        ->  false
                //   $c instance of document-node()  ->  true, and string($c) is "" — content lost
                //
                // The LOCAL variable path already gets this right; its equivalent list
                // (isNodeItemType, ~line 21520) covers nine item types where this one covered
                // three. Only the two kinds proven broken are added — text() and document-node()
                // already behave correctly through the legacy route, so widening the list to
                // match local exactly would change working behaviour on no evidence.
                var needsNodeOrphan = global.As != null &&
                    global.As.ItemType is ItemType.Element or ItemType.Attribute or ItemType.Node
                                        or ItemType.Comment or ItemType.ProcessingInstruction;
                // Map / array / function / record items must come through the accumulator so
                // xsl:map / xsl:array constructions land as the live Dictionary or List object,
                // not as their JSON-serialized text form (the default top-level fallback path).
                // Without this, `<xsl:variable as="map(*)"><xsl:map>…</xsl:map></xsl:variable>`
                // ends up as a JSON string and downstream `map:contains($v, …)` calls fail with
                // XPTY0004 "must be a single map".
                var isContainerItem = global.As != null &&
                    global.As.ItemType is ItemType.Map or ItemType.Array
                                        or ItemType.Function or ItemType.Record;
                var isSequenceType = global.As != null &&
                    (global.As.Occurrence == Occurrence.ZeroOrMore
                    || global.As.Occurrence == Occurrence.OneOrMore
                    || needsNodeOrphan
                    || isContainerItem);

                if (isSequenceType)
                {
                    // Use sequence accumulator to collect individual items from xsl:sequence
                    context.BeginSequenceCollection();
                    // When the target type is text(), collect each text write as a separate
                    // accumulator item so they remain individual text nodes. So for a sequence
                    // of atomic values, as a local variable does.
                    var needsTextCollection = global.As?.ItemType is ItemType.Text
                        || DefaultXsltExecutionContext.KeepsTextNodesApartAsAtomicValues(global.As);
                    var savedCollectText = context._collectTextAsSequenceItems;
                    var savedElemDepth = context._serializingElementDepth;
                    if (needsTextCollection)
                    {
                        context._collectTextAsSequenceItems = true;
                        context._serializingElementDepth = 0;
                    }
                    var savedLen = outputBuilder.Length;
                    try
                    { await global.Content.ExecuteAsync(context).ConfigureAwait(false); }
                    finally
                    {
                        context._collectTextAsSequenceItems = savedCollectText;
                        context._serializingElementDepth = savedElemDepth;
                    }
                    var textContent = outputBuilder.ToString(savedLen, outputBuilder.Length - savedLen);
                    outputBuilder.Length = savedLen;

                    var collected = context.EndSequenceCollection();

                    // Combine accumulated items with serialized literal elements
                    var seqItems = new List<object?>();
                    var wrapAsTextNode = context._nodeStore != null && global.As != null
                        && global.As.ItemType is ItemType.Text or ItemType.Node;
                    foreach (var item in collected)
                    {
                        if (item != null)
                        {
                            if (wrapAsTextNode && item is string strItem)
                            {
                                var textId = context._nodeStore!.NextId();
                                seqItems.Add(new Xdm.Nodes.XdmText
                                {
                                    Id = textId,
                                    Document = DocumentId.None,
                                    Parent = NodeId.None,
                                    Value = strItem
                                });
                            }
                            else if (wrapAsTextNode && item is Xdm.TextNodeItem tni)
                            {
                                var textId = context._nodeStore!.NextId();
                                seqItems.Add(new Xdm.Nodes.XdmText
                                {
                                    Id = textId,
                                    Document = DocumentId.None,
                                    Parent = NodeId.None,
                                    Value = tni.Value
                                });
                            }
                            else
                            {
                                seqItems.Add(item);
                            }
                        }
                    }
                    // base-uri-046: a parentless deep xsl:copy-of ROOT that KEEPS a RELATIVE
                    // xml:base attribute arrives here via the sequence accumulator (textContent
                    // is empty, so the reparse fixup below is bypassed). fn:base-uri needs the
                    // construction base stamped on BaseUri: ComputeBaseUri's explicit-xml:base
                    // branch resolves the relative xml:base against elem.BaseUri when the node is
                    // parentless. Scope strictly to roots that (a) have an explicit xml:base and
                    // (b) have no BaseUri yet, so no-xml:base source copies — which must keep
                    // returning their preserved CopySourceBaseUri — are untouched.
                    if (context._nodeStore != null)
                    {
                        var rootBaseUri = XsltTransformEngine.UriString(global.BaseUri)
                            ?? XsltTransformEngine.UriString(_stylesheet.BaseUri);
                        if (rootBaseUri != null)
                        {
                            foreach (var it in seqItems)
                            {
                                if (it is XdmElement rootEl && rootEl.BaseUri == null
                                    && (!rootEl.Parent.HasValue || rootEl.Parent.Value == NodeId.None)
                                    && ElementHasExplicitXmlBaseAttr(context._nodeStore, rootEl))
                                {
                                    rootEl.BaseUri = rootBaseUri;
                                }
                            }
                        }
                    }

                    if (!string.IsNullOrEmpty(textContent) && context._nodeStore != null && textContent.Contains('<', StringComparison.Ordinal))
                    {
                        try
                        {
                            var globalSeqBaseUri = XsltTransformEngine.UriString(global.BaseUri) ?? XsltTransformEngine.UriString(_stylesheet.BaseUri);

                            // Stream-parse rather than allocating a full XmlDocument.
                            var initSettings = new System.Xml.XmlReaderSettings
                            {
                                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                                IgnoreWhitespace = false,
                                IgnoreComments = false,
                                IgnoreProcessingInstructions = false,
                            };
                            using var initStringReader = new System.IO.StringReader($"<_seq_root_>{textContent}</_seq_root_>");
                            using var initReader = System.Xml.XmlReader.Create(initStringReader, initSettings);
                            var initParsed = new List<object?>();
                            context.ReadAsBodyChunkChildren(initReader, initParsed);

                            // When as="document-node()", create a proper XdmDocument node
                            // wrapping the content, rather than extracting individual children
                            if (global.As?.ItemType == ItemType.Document)
                            {
                                var docId = context._nodeStore.NextId();
                                var children = new List<NodeId>();
                                NodeId docElementId = NodeId.None;
                                foreach (var item in initParsed)
                                {
                                    if (item is XdmNode cn)
                                    {
                                        cn.Parent = docId;
                                        children.Add(cn.Id);
                                        if (cn is XdmElement && docElementId == NodeId.None)
                                            docElementId = cn.Id;
                                    }
                                }
                                string? docElemLocalName = docElementId != NodeId.None
                                    ? (context._nodeStore.GetNode(docElementId) as XdmElement)?.LocalName : null;
                                var docNode = new XdmDocument
                                {
                                    StringValueResolver = context._nodeStore.StringValueResolver,
                                    Id = docId,
                                    Document = new DocumentId(1),
                                    Parent = NodeId.None,
                                    DocumentElement = docElementId,
                                    Children = children,
                                    DocumentElementLocalName = docElemLocalName,
                                };
                                docNode.BaseUri = globalSeqBaseUri;
                                context._nodeStore.Register(docNode);
                                seqItems.Add(docNode);
                            }
                            else
                            {
                                foreach (var item in initParsed)
                                {
                                    // Detach children from the synthetic _seq_root_ wrapper
                                    // so they become parentless nodes per XSLT as="node()*" semantics
                                    if (item is XdmNode childNode)
                                    {
                                        childNode.Parent = null;
                                        // Set construction context base URI so parentless
                                        // ELEMENTS can resolve relative xml:base attributes.
                                        // Elements only: for a comment, text or PI node
                                        // ComputeBaseUri returns BaseUri directly as the answer
                                        // rather than as a base to resolve an xml:base against,
                                        // so stamping it made a parentless constructed comment
                                        // report the stylesheet's base URI where XDM requires
                                        // the empty sequence (base-uri-015). The sibling
                                        // accumulator-path block above is already scoped to
                                        // XdmElement for the same reason; this one was not.
                                        // Text nodes escaped the bug only because ItemType.Text
                                        // is absent from needsNodeOrphan and so never reaches
                                        // this path.
                                        if (globalSeqBaseUri != null && childNode is XdmElement)
                                            childNode.BaseUri = globalSeqBaseUri;
                                    }
                                    seqItems.Add(item);
                                }
                            }
                        }
                        catch (System.Xml.XmlException)
                        {
                            var seqBaseUri = XsltTransformEngine.UriString(global.BaseUri) ?? XsltTransformEngine.UriString(_stylesheet.BaseUri);
                            seqItems.Add(new ResultTreeFragment(textContent, seqBaseUri));
                        }
                    }
                    else if (!string.IsNullOrEmpty(textContent))
                    {
                        // When as="text()" or as="node()", create actual text nodes
                        if (context._nodeStore != null && global.As != null
                            && global.As.ItemType is ItemType.Text or ItemType.Node or ItemType.Item)
                        {
                            var textId = context._nodeStore.NextId();
                            var textNode = new Xdm.Nodes.XdmText
                            {
                                Id = textId,
                                Document = DocumentId.None,
                                Parent = NodeId.None,
                                Value = textContent
                            };
                            seqItems.Add(textNode);
                        }
                        else
                        {
                            seqItems.Add(textContent);
                        }
                    }

                    // Apply type coercion from the as="" declaration
                    if (global.As != null && global.As.ItemType != ItemType.Item && global.As.ItemType != ItemType.Node)
                    {
                        for (int si = 0; si < seqItems.Count; si++)
                            seqItems[si] = PhoenixmlDb.XQuery.Execution.TypeCastHelper.CastValue(seqItems[si], global.As.ItemType);
                    }

                    // For ExactlyOne/ZeroOrOne: check cardinality, then unwrap to single item.
                    // The unwrap used to bind null whenever the count was not 1, so a global
                    // declared as="element()" whose body produced two elements bound the EMPTY
                    // SEQUENCE — silently. empty() then returned true, xsl:if took the other
                    // branch and xsl:for-each never ran its body, so the stylesheet produced
                    // output with a section missing and nothing raised anywhere. Locals have
                    // carried this check since they were written (see the xsl:variable seam in
                    // DefaultXsltExecutionContext.Variables); globals never reached it.
                    var occurrence = global.As!.Occurrence;
                    if (occurrence == Occurrence.ExactlyOne && seqItems.Count != 1)
                        throw new XsltException($"XTTE0570: Variable ${global.Name.LocalName} value does not match declared type {global.As.ItemType} {global.As.Occurrence}"
                            + $" — the body produced {DefaultXsltExecutionContext.DescribeSequenceForDiagnostics(seqItems)}");
                    if (occurrence == Occurrence.ZeroOrOne && seqItems.Count > 1)
                        throw new XsltException($"XTTE0570: Variable ${global.Name.LocalName} value does not match declared type {global.As.ItemType} {global.As.Occurrence}"
                            + $" — the body produced {DefaultXsltExecutionContext.DescribeSequenceForDiagnostics(seqItems)}");
                    if (occurrence == Occurrence.ExactlyOne || occurrence == Occurrence.ZeroOrOne)
                        context.GlobalVariables[global.Name] = seqItems.Count == 1 ? seqItems[0] : null;
                    else
                        context.GlobalVariables[global.Name] = seqItems.Count > 0 ? seqItems.ToArray() : Array.Empty<object?>();
                }
                else
                {
                    await BindGlobalFromContentAsync(context, global, outputBuilder,
                        XsltTransformEngine.UriString(_stylesheet.BaseUri)).ConfigureAwait(false);
                }
                }
                finally { context._globalsBeingEvaluated.Remove(global.Name); }
            }
            else
            {
                // Per XSLT spec: variable with no select and no content defaults to empty
                // value. The exact "empty" semantics depend on the declared `as=` type:
                //   - cardinality allows empty (?, *) → empty sequence (null)
                //   - cardinality requires ≥1 (1, +) → XTDE0700 for param, "" for variable
                //     (the legacy "empty string" default for untyped variables)
                //
                // The previous code treated the null/"" choice based on `IsParam` rather
                // than on the type's cardinality, so an `xsl:variable as="element()*"`
                // with no value got "" — and downstream `<xsl:sequence select="$x"/>`
                // emitted the empty string as a stray item, breaking sequence
                // construction (Docbook TNG `$v:user-title-groups` → `$v:title-groups`
                // got an extra empty-string item, then iterate failed XPTY0020 trying
                // to navigate `@xpath` on the string).
                  // Occurrence.Zero is empty-sequence(): binding ANY item to it is a type error by
                  // definition, so the empty sequence is the only correct value. It fell through to
                  // the empty-string default below, which made <xsl:variable as="empty-sequence()"/>
                  // hold one item. XSpec declares $x:saxon-config exactly that way and guards on
                  // `=> exists()`, so 47 of its suites terminated on a bogus Saxon-config error.
                if (global.As != null
                    && (global.As.Occurrence == Occurrence.Zero
                        || global.As.Occurrence == Occurrence.ZeroOrOne
                        || global.As.Occurrence == Occurrence.ZeroOrMore))
                    context.GlobalVariables[global.Name] = null;
                else if (global.IsParam && global.As != null
                    && (global.As.Occurrence == Occurrence.ExactlyOne
                        || global.As.Occurrence == Occurrence.OneOrMore))
                {
                    // XTDE0700: param requires a typed value but none supplied and no default
                    throw new XsltException(
                        $"XTDE0700: Parameter ${global.Name.LocalName} requires type {global.As} but no value was supplied");
                }
                else
                    context.GlobalVariables[global.Name] = "";
            }
            }
            catch (Exception ex) when (IsDeferrableGlobalError(ex))
            {
                // Bind the global to a value that re-raises this error if — and only if —
                // something actually reads it. See IsDeferrableGlobalError. Without this the
                // failure is fatal at load time; with the earlier "skip and continue" shape a
                // later reference reported XPST0008 "not defined", naming the wrong problem.
                if (ex is XsltException deferred)
                    deferred.IsDeferredGlobalError = true;
                // The rethrow fires wherever the global is first READ, which may be inside an
                // xsl:try. XSLT 3.0 evaluates globals outside any try's dynamic scope, so the
                // error must not become catchable just because the read happened there
                // (try-028). Marked type-agnostically: FOAR0001 arrives as an XQuery exception,
                // which carries no IsDeferredGlobalError flag to set.
                DeferredGlobalError.Mark(ex);
                var captured = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex);
                context.GlobalVariables[global.Name] = new LazyValue(() =>
                {
                    captured.Throw();
                    return ValueTask.FromResult<object?>(null);
                });
            }
            finally
            {
                context._currentGlobalPackage = savedGlobalPkg;
                context.RestoreCurrentOutputUri(savedOutputUri);
                if (absentFocus)
                    context.PopContextItem();
                if (xslOrigScopePushed)
                    context.PopScope();
                if (globalSbu != null)
                    context.PopStaticBaseUri();
                if (global.Version != null)
                    context.PopVersion();
            }
        }
        // Clear pending map — all globals should be initialized now
        context._pendingGlobals = null;

        // Initialize package-local shadow globals (same-named globals from a used package that
        // could not take the principal QName slot). Each is evaluated in its OWN package's
        // context and stored per (package, name) so a reference from that package resolves it
        // ahead of the principal binding (use-package-175 / use-package-176).
        await InitializePackageShadowGlobalsAsync(context).ConfigureAwait(false);
    }

    /// <summary>
    /// Eagerly evaluates each package-local shadow global (see
    /// <see cref="XsltStylesheet.PackageLocalShadowVariables"/>) in its declaring package's
    /// context and records the value in the per-package overlay
    /// (<see cref="DefaultXsltExecutionContext._packageShadowGlobals"/>). Non-package
    /// stylesheets have no shadow variables, so this is a no-op for them.
    /// </summary>
    private static async Task InitializePackageShadowGlobalsAsync(DefaultXsltExecutionContext context)
    {
        var shadows = context._stylesheet.PackageLocalShadowVariables;
        if (shadows.Count == 0)
            return;

        foreach (var variable in shadows)
        {
            var pkg = variable.PackageStylesheet;
            if (pkg == null)
                continue;
            var key = (pkg, variable.Name);
            if (context._packageShadowGlobals.ContainsKey(key))
                continue;

            // Report this package as the current one while evaluating so nested package-local
            // resolution (this variable's select/content, decimal formats, etc.) sees it.
            var savedGlobalPackage = context._currentGlobalPackage;
            context._currentGlobalPackage = pkg;
            var savedOutputUri = context.ClearCurrentOutputUri();
            try
            {
                object? value;
                if (variable.Select != null)
                {
                    value = DefaultXsltExecutionContext.CoerceGlobalSelectValue(
                        await context.EvaluateAsync(variable.Select).ConfigureAwait(false), variable.As);
                    context.CheckGlobalSelectValue(value, variable.As, variable.Name, isParam: false);
                }
                else if (variable.Content != null)
                    value = await context.EvaluateSequenceConstructorAsync(variable.Content).ConfigureAwait(false);
                else
                    value = "";
                context._packageShadowGlobals[key] = value;
            }
            finally
            {
                context._currentGlobalPackage = savedGlobalPackage;
                context.RestoreCurrentOutputUri(savedOutputUri);
            }
        }
    }

    /// <summary>
    /// A global variable or parameter of a library package has no context item: the global
    /// context item is the principal package's (XSLT 3.0 §2.3.2), so `.` in it is XPDY0002. The
    /// principal's context item was in scope, so count(//*) counted the principal source (W3C
    /// package-912). An overriding variable is the using package's and keeps the focus.
    /// </summary>
    private static bool PushLibraryGlobalFocus(DefaultXsltExecutionContext context, GlobalDeclaration global)
    {
        if (global.PackageStylesheet is null || global.OriginalDeclaration is XsltVariable { OriginalVariable: not null })
            return false;
        context.PushContextItem(PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus, 0, 0);
        return true;
    }

    /// <summary>
    /// Initializes a single pending global variable on demand (lazy evaluation).
    /// Called by GetVariable when a variable isn't in GlobalVariables but is in _pendingGlobals.
    /// </summary>
    internal static async Task InitializePendingGlobalAsync(
        DefaultXsltExecutionContext context,
        GlobalDeclaration global,
        StringBuilder outputBuilder)
    {
        // Remove from pending to prevent re-entrant initialization
        context._pendingGlobals!.Remove(global.Name);

        // Push per-element version for backwards-compatible mode propagation
        if (global.Version != null)
            context.PushVersion(global.Version);
        // Push the global declaration's own module URI as the static base URI — see
        // matching comment in InitializeGlobalsAsync. Required for static-base-uri()
        // inside a global declared in an imported/included module to return the
        // module's own URI rather than the principal stylesheet's.
        var globalSbu = XsltTransformEngine.UriString(global.BaseUri);
        if (globalSbu != null)
            context.PushStaticBaseUri(globalSbu);
        // Report this global's owning package as the current component package while it is
        // evaluated (private-across-boundary enforcement in GetVariable). null for principal.
        // Set BEFORE binding $xsl:original (which evaluates the overridden original whose
        // select may reference a private sibling of the used package — override-v-001/003/004).
        var savedGlobalPkg = context._currentGlobalPackage;
        context._currentGlobalPackage = global.PackageStylesheet;
        var absentFocus = PushLibraryGlobalFocus(context, global);
        // Absent while a global is evaluated, also on demand from inside a template (XSLT 3.0
        // §25.3, xslt#561); the template's own current output URI comes back when it ends.
        var savedOutputUri = context.ClearCurrentOutputUri();
        // Bind $xsl:original if this is an overriding xsl:variable referencing it.
        bool xslOrigScopePushed;
        try
        {
            xslOrigScopePushed = await context.TryPushXslOriginalVariableBindingAsync(global, outputBuilder).ConfigureAwait(false);
        }
        catch
        {
            context.RestoreCurrentOutputUri(savedOutputUri);
            throw;
        }
        try
        {
            var externalParams = context._options.InitialParameters;
            if (global.IsParam && externalParams.TryGetValue(global.Name, out var suppliedValue))
            {
                // Converted to the declared type and checked once (BoundExternalParameter, XSLT 3.0 §9.5).
                context.GlobalVariables[global.Name] = context.BoundExternalParameter(global.Name, suppliedValue, global.As);
            }
            else if (global.Select != null)
            {
                context._globalsBeingEvaluated.Add(global.Name);
                try
                {
                    var value = global.FixedStaticValue
                        ?? await context.EvaluateAsync(global.Select).ConfigureAwait(false);
                    context.CheckKindTestTypes(value, global.As, global.Name);
                    var bound = context.CastToDeclaredSchemaType(
                        DefaultXsltExecutionContext.CoerceGlobalSelectValue(value, global.As), global.As);
                    context.CheckGlobalSelectValue(bound, global.As, global.Name, global.IsParam);
                    context.GlobalVariables[global.Name] = bound;
                }
                finally { context._globalsBeingEvaluated.Remove(global.Name); }
            }
            else if (global.Content != null)
            {
                // Same binding rules as the eager pass — see BindGlobalFromContentAsync. This
                // used to store the serialized content as a raw xs:string, ignoring `as`, so a
                // global reached lazily bound a string where the eager pass bound a document
                // node. Which pass reached it depended on whether the dependency analysis had
                // spotted the reference, making the TYPE of a variable depend on how another
                // expression happened to name it.
                context._globalsBeingEvaluated.Add(global.Name);
                try
                {
                    // No principal-stylesheet fallback here: the lazy pass is static and the
                    // global's own BaseUri (used first inside) is what mattered before.
                    await BindGlobalFromContentAsync(context, global, outputBuilder, null)
                        .ConfigureAwait(false);
                }
                finally { context._globalsBeingEvaluated.Remove(global.Name); }
            }
            else
            {
                // A declared type that permits or requires emptiness takes the empty sequence,
                // not the empty string. Two faults here: Occurrence.Zero (empty-sequence()) was
                // not covered at all, and the whole branch was restricted to params - a VARIABLE
                // declared as="empty-sequence()" or as="item()?" needs it just as much, since the
                // empty string is one item and satisfies neither type.
                if (global.As != null
                    && (global.As.Occurrence == Occurrence.Zero
                        || global.As.Occurrence == Occurrence.ZeroOrOne
                        || global.As.Occurrence == Occurrence.ZeroOrMore))
                    context.GlobalVariables[global.Name] = null;
                else
                    context.GlobalVariables[global.Name] = "";
            }
        }
        finally
        {
            context._currentGlobalPackage = savedGlobalPkg;
            context.RestoreCurrentOutputUri(savedOutputUri);
            if (absentFocus)
                context.PopContextItem();
            if (xslOrigScopePushed)
                context.PopScope();
            if (globalSbu != null)
                context.PopStaticBaseUri();
            if (global.Version != null)
                context.PopVersion();
        }
    }

    /// <summary>
    /// Adds transitive dependencies from function calls to the dependency set.
    /// </summary>
    /// <summary>
    /// Binds a global variable/parameter whose value comes from a CONTENT sequence constructor,
    /// honouring its declared <c>as</c> type.
    /// </summary>
    /// <remarks>
    /// Shared by the eager dependency-ordered pass and the lazy on-demand pass. It was not:
    /// the lazy path had its own two-line version that stored the serialized content as a raw
    /// xs:string and ignored <c>as</c> entirely. So the SAME declaration bound a document node
    /// or a string depending only on which pass happened to reach it first.
    ///
    /// The eager path already carried a fix for exactly this, from Martin Honnen's DocBook
    /// report — "falling through to the RTF/string path produced an xs:string, which then
    /// failed axis-step evaluation with XPTY0020". That fix was applied to one of the two
    /// paths. XSpec then hit the other one, with the same error code, on 20 suites.
    /// </remarks>
    private static async ValueTask BindGlobalFromContentAsync(
        DefaultXsltExecutionContext context, GlobalDeclaration global, StringBuilder outputBuilder,
        string? stylesheetBaseUri)
    {
        if (global.Content == null)
            return;
                var savedLen = outputBuilder.Length;
                // A global bound from CONTENT is evaluated to its OWN value, so its body must not
                // append into the accumulator of whatever is mid-evaluation around it. Globals are
                // bound lazily on first reference, and that reference can occur inside a typed
                // variable's body — where an accumulator IS active. The global's own
                // xsl:sequence then appended into that variable's accumulator, so the variable
                // bound its own item PLUS the global's: `as="xs:anyURI"` came back holding two
                // items. DocBook xslTNG `vp:chunk-output-base-uri` reaches
                // `xs:anyURI($chunk-output-base-uri)` exactly so, and the two items surfaced far
                // downstream as XPTY0004 from flatten-path(). Nulling it restores the same path a
                // top-level eager binding already takes; the local-variable and function seams
                // isolate this the same way.
                // ISOLATION applies to every content-bound global: its body must not append into
                // the accumulator of whatever is mid-evaluation around it. CAPTURE applies only to
                // an ATOMIC declared type, because only that case is bound from the body's items —
                // every other case is bound from the SERIALIZED TEXT, and installing an accumulator
                // diverts text into it (WriteTextItem accumulates whenever one is present, with no
                // further gate), silently emptying RTF / text() / node() / document-node() globals.
                // null is therefore the correct isolation for those: it is exactly what a top-level
                // eager binding already sees.
                // A document-node() whose body is xsl:document instructions only: the documents
                // they make are taken as they are, a validated one with its type annotations.
                // Read again from their text, they were untyped (W3C match-054..056).
                var documentsOnly = global.As is { ItemType: ItemType.Document }
                    && global.Content.Instructions.Count > 0
                    && global.Content.Instructions.All(static i => i is XsltDocument);
                var wantsItemCapture = global.As != null
                    && (documentsOnly || global.As.ItemType is not (ItemType.Text or ItemType.Node
                        or ItemType.Item or ItemType.Document));
                var globalAccumulator = wantsItemCapture ? new List<object?>() : null;
                var savedGlobalAccumulator = context.SwapSequenceAccumulator(globalAccumulator);
                // Capture xsl:sequence items WITHOUT diverting text: with an accumulator installed,
                // WriteText routes text into it, and every binding path below that reads the
                // serialized content (RTF, text(), node(), document-node()) would silently lose it.
                var savedCollectText = context.SwapCollectTextAsSequenceItems(false);
                XdmDocument? typedTree = null;
                try
                {
                    if (global.As == null)
                        typedTree = await context.ExecuteGlobalBodyAsync(global.Content,
                            XsltTransformEngine.UriString(global.BaseUri) ?? stylesheetBaseUri).ConfigureAwait(false);
                    else
                        await global.Content.ExecuteAsync(context).ConfigureAwait(false);
                }
                catch
                {
                    // What the body wrote before it failed is not output. The error of a global
                    // variable is kept for its first use; where nothing uses the variable the
                    // transformation goes on, and what was left here came out in the result
                    // ahead of it.
                    if (outputBuilder.Length > savedLen)
                        outputBuilder.Length = savedLen;
                    throw;
                }
                finally
                {
                    context.SwapCollectTextAsSequenceItems(savedCollectText);
                    context.SwapSequenceAccumulator(savedGlobalAccumulator);
                }
                var content = outputBuilder.ToString(savedLen, outputBuilder.Length - savedLen);
                outputBuilder.Length = savedLen;
                var globalBaseUri = XsltTransformEngine.UriString(global.BaseUri) ?? stylesheetBaseUri;
                // The content is the body's SERIALIZED output, so a text value bound from it must
                // have its references decoded: a global <xsl:variable as="xs:string">^[^&amp;]</...>
                // held the 9 characters "^[^&amp;]", where a local variable held "^[^&]".
                var text = content.Contains('<', StringComparison.Ordinal)
                    ? content
                    : DefaultXsltExecutionContext.DecodeSerializedText(content);
                // XSLT 2.0: variables with content and no 'as' always create a temporary tree
                if (global.As == null)
                    context.GlobalVariables[global.Name] = new ResultTreeFragment(content, globalBaseUri)
                    {
                        // The tree with its type annotations, where an element in it was
                        // validated; the text read again would be untyped.
                        CachedDocumentNode = typedTree,
                    };
                // Isolating the accumulator (above) is only half of it: this path binds from the
                // SERIALIZED TEXT, so typed items the body produced via xsl:sequence would be
                // dropped — an xs:anyURI("") serializes to nothing and the empty-content guard
                // below then bound the empty sequence, turning "two items" into "no items".
                // Consume the body's own items the way the eager pass and the local-variable seam
                // already do: cast to the declared item type, then unwrap for ExactlyOne/ZeroOrOne.
                // ATOMIC declared types only. A node-ish type (text()/node()/item()/
                // document-node()) is bound by the branches below, which REGISTER the node
                // they build — an accumulator here holds an internal TextNodeItem marker, and
                // binding that directly gave a value that `except`/`union` refused as "not a
                // node". Installing an accumulator also reroutes text away from the serialized
                // content those branches read, so they must keep seeing it.
                else if (documentsOnly && content.Length == 0 && globalAccumulator is { Count: > 0 }
                    && globalAccumulator.TrueForAll(static d => d is XdmDocument))
                {
                    var documents = globalAccumulator;
                    var occ = global.As.Occurrence;
                    if ((occ == Occurrence.ExactlyOne && documents.Count != 1) || (occ == Occurrence.ZeroOrOne && documents.Count > 1))
                        throw new XsltException($"XTTE0570: Variable ${global.Name.LocalName} value does not match declared type {global.As.ItemType} {global.As.Occurrence}"
                            + $" — the body produced {DefaultXsltExecutionContext.DescribeSequenceForDiagnostics(documents.ToArray())}");
                    context.GlobalVariables[global.Name] = documents.Count == 1 ? documents[0] : documents.ToArray();
                }
                else if (globalAccumulator is { Count: > 0 } && content.Length == 0
                    && global.As.ItemType is not (ItemType.Text or ItemType.Node
                        or ItemType.Item or ItemType.Document))
                {
                    var items = globalAccumulator.ToArray();
                    if (global.As.ItemType != ItemType.Item && global.As.ItemType != ItemType.Node)
                    {
                        for (var gi = 0; gi < items.Length; gi++)
                            items[gi] = PhoenixmlDb.XQuery.Execution.TypeCastHelper.CastValue(items[gi], global.As.ItemType);
                    }
                    // Cardinality, before the unwrap — same rule as the eager pass above and the
                    // local xsl:variable seam. Without it this branch bound the whole array when
                    // the count did not match, so a global as="xs:integer" whose body produced two
                    // items held BOTH of them and the error surfaced far downstream, or not at all.
                    var occ = global.As.Occurrence;
                    if (occ == Occurrence.ExactlyOne && items.Length != 1)
                        throw new XsltException($"XTTE0570: Variable ${global.Name.LocalName} value does not match declared type {global.As.ItemType} {global.As.Occurrence}"
                            + $" — the body produced {DefaultXsltExecutionContext.DescribeSequenceForDiagnostics(items)}");
                    if (occ == Occurrence.ZeroOrOne && items.Length > 1)
                        throw new XsltException($"XTTE0570: Variable ${global.Name.LocalName} value does not match declared type {global.As.ItemType} {global.As.Occurrence}"
                            + $" — the body produced {DefaultXsltExecutionContext.DescribeSequenceForDiagnostics(items)}");
                    context.GlobalVariables[global.Name] =
                        (occ == Occurrence.ExactlyOne || occ == Occurrence.ZeroOrOne)
                            ? (items.Length == 1 ? items[0] : items)
                            : items;
                }
                else if (context._nodeStore != null
                    && global.As.ItemType is ItemType.Text or ItemType.Node
                    && !content.Contains('<', StringComparison.Ordinal))
                {
                    // as="text()" or as="node()": create proper XDM text node.
                    // REGISTER it. Taking an id from the store without registering leaves a node
                    // the store cannot resolve, and node identity is resolved through the store —
                    // so `except`, `union` and `intersect` reported "An operand of the except
                    // operator is not a node" for a variable that is one. The document-node()
                    // branch directly below has always registered; this one did not.
                    var textId = context._nodeStore.NextId();
                    var globalText = new Xdm.Nodes.XdmText
                    {
                        Id = textId,
                        Document = DocumentId.None,
                        Parent = NodeId.None,
                        Value = text
                    };
                    context._nodeStore.Register(globalText);
                    context.GlobalVariables[global.Name] = globalText;
                }
                else if (context._nodeStore != null && global.As.ItemType == ItemType.Document)
                {
                    // as="document-node()": parse content into a proper XdmDocument so
                    // downstream `/` and `*` axis steps work. Falling through to the RTF/string
                    // path produced an xs:string "" for empty content, which then failed
                    // axis-step evaluation with XPTY0020 (Martin Honnen's Docbook TNG
                    // $v:templates → fp:construct-templates path).
                    var docId = context._nodeStore.NextId();
                    var docChildren = new List<NodeId>();
                    NodeId docElementId = NodeId.None;
                    string? docElemLocalName = null;
                    var sb = new StringBuilder();
                    if (content.Length > 0)
                    {
                        try
                        {
                            var settings = new System.Xml.XmlReaderSettings
                            {
                                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                                IgnoreWhitespace = false,
                                IgnoreComments = false,
                                IgnoreProcessingInstructions = false,
                            };
                            using var sr = new System.IO.StringReader($"<_doc_root_>{content}</_doc_root_>");
                            using var rdr = System.Xml.XmlReader.Create(sr, settings);
                            var children = new List<object?>();
                            context.ReadAsBodyChunkChildren(rdr, children);
                            foreach (var item in children)
                            {
                                if (item is XdmNode cn)
                                {
                                    cn.Parent = docId;
                                    docChildren.Add(cn.Id);
                                    if (cn is XdmElement xe)
                                    {
                                        if (docElementId == NodeId.None)
                                            docElementId = cn.Id;
                                        docElemLocalName ??= xe.LocalName;
                                    }
                                    sb.Append(cn.StringValue);
                                }
                            }
                        }
                        catch (System.Xml.XmlException)
                        {
                            // Malformed content (e.g. raw text). Empty document; the
                            // failure will surface elsewhere if it matters.
                        }
                    }
                    var docNode = new XdmDocument
                    {
                        StringValueResolver = context._nodeStore.StringValueResolver,
                        Id = docId,
                        Document = new DocumentId(1),
                        Parent = NodeId.None,
                        DocumentElement = docElementId,
                        Children = docChildren,
                        DocumentElementLocalName = docElemLocalName,
                        _stringValue = sb.ToString(),
                    };
                    // Carry the variable's base URI so base-uri()/document()/relative-URI
                    // resolution inside the temp tree works (mirrors the as="item()*" sibling
                    // above). Without it the document-node temp tree had a null base URI.
                    docNode.BaseUri = globalBaseUri;
                    context._nodeStore.Register(docNode);
                    context.GlobalVariables[global.Name] = docNode;
                }
                else
                {
                    // An executing-but-empty body (e.g. an xsl:if with a false test, or an
                    // xsl:for-each over an empty sequence) produces no content. For a declared
                    // type that permits the empty sequence (?, *) the value is the EMPTY
                    // SEQUENCE — NOT an empty string. Binding "" here made a value comparison
                    // against the variable atomize it as xs:string: XSpec's x:saxon-version
                    // (as="xs:integer?", empty for a non-Saxon processor) raised a spurious
                    // XPTY0004 on `$x:saxon-version lt x:pack-version((11,0))`. Mirrors the
                    // local-variable guard (see BindVariableAsync).
                    if (content.Length == 0
                        && global.As.Occurrence is Occurrence.ZeroOrOne or Occurrence.ZeroOrMore)
                    {
                        context.GlobalVariables[global.Name] = null;
                    }
                    // For global xsl:variable with as="atomic-type" body, coerce the body's
                    // text content to the declared type. Without this, the variable was
                    // bound to the raw STRING (e.g. "2147483647") and downstream comparisons
                    // like `$depth gt 1` failed with XPTY0004 ("Cannot compare xs:string with
                    // numeric type"). Found in Docbook xslTNG `vp:section-toc-depth`
                    // (as="xs:integer" with xsl:choose+xsl:sequence body) — minimal repro:
                    // `<xsl:variable as="xs:integer"><xsl:sequence select="2147483647"/></xsl:variable>`.
                    else if (DefaultXsltExecutionContext.IsCastableAtomicTypePublic(global.As.ItemType)
                        && !content.Contains('<', StringComparison.Ordinal))
                    {
                        // Cast the body's text value to the declared atomic type via the
                        // canonical caster (covers untypedAtomic/anyURI/G*/date-time/duration
                        // that the narrower TryCoerceStringToType/IsStrictAtomicType gate missed,
                        // so `instance of xs:TYPE` now holds — attr/as-0105, as-0111).
                        object? coerced;
                        try
                        {
                            // A derived built-in type (as="xs:int") is cast to itself, not to the
                            // base type it maps to.
                            coerced = global.As.LocalTypeName is { } derived
                                && PhoenixmlDb.XQuery.Execution.TypeCastHelper.BuiltInTypedValue(derived, text) is { } derivedValue
                                ? derivedValue
                                : PhoenixmlDb.XQuery.Execution.TypeCastHelper.CastValue(text, global.As.ItemType);
                        }
                        catch (Exception ex) when (ex is not OutOfMemoryException and not StackOverflowException)
                        { _ = ex; coerced = null; }
                        context.GlobalVariables[global.Name] = coerced ?? (object)text;
                    }
                    else
                    {
                        context.GlobalVariables[global.Name] = content.Contains('<', StringComparison.Ordinal)
                            ? new ResultTreeFragment(content)
                            : (object)text;
                    }
                }
    }

    private static void AddTransitiveFunctionDependencies(
        HashSet<QName> functionRefs,
        Dictionary<QName, HashSet<QName>> functionDeps,
        HashSet<QName> globalNames,
        HashSet<QName> deps)
    {
        foreach (var funcRef in functionRefs)
        {
            HashSet<QName>? funcVarDeps = null;

            // Direct lookup (works when namespace IDs match)
            if (!functionDeps.TryGetValue(funcRef, out funcVarDeps) && funcRef.Namespace == default && funcRef.Prefix != null)
            {
                // XPath parser doesn't resolve namespaces at parse time, so function calls
                // have NamespaceId.None with a prefix. Match by prefix + localname against
                // the resolved function names in the dependency map.
                foreach (var (key, value) in functionDeps)
                {
                    if (key.LocalName == funcRef.LocalName && key.Prefix == funcRef.Prefix)
                    {
                        funcVarDeps = value;
                        break;
                    }
                }
            }

            if (funcVarDeps != null)
            {
                foreach (var varDep in funcVarDeps)
                {
                    if (globalNames.Contains(varDep))
                        deps.Add(varDep);
                }
            }
        }
    }

    /// <summary>
    /// Sets <see cref="GlobalDeclaration.FixedStaticValue"/> for each static variable whose
    /// select reads a global that the winning declarations make non-static.
    /// </summary>
    private static void FixStaticValuesThatReadNonStaticGlobals(List<GlobalDeclaration> globals)
    {
        var nonStatic = globals
            .Where(g => g.OriginalDeclaration is not (Ast.XsltVariable { Static: true } or Ast.XsltParam { Static: true }))
            .Select(g => g.Name)
            .ToHashSet();
        if (nonStatic.Count == 0)
            return;
        foreach (var global in globals)
        {
            if (global.OriginalDeclaration is not Ast.XsltVariable { Static: true, CompileTimeValue: { } value } || global.Select is null)
                continue;
            var collector = new DependencyCollector();
            collector.Walk(global.Select);
            if (collector.VariableRefs.Overlaps(nonStatic))
                global.FixedStaticValue = value;
        }
    }

    /// <summary>
    /// Recursively collects global declarations from a stylesheet and its imports.
    /// Main stylesheet declarations take precedence over imported ones (first seen wins).
    /// </summary>
    private static void CollectGlobalDeclarations(
        XsltStylesheet stylesheet,
        List<GlobalDeclaration> globals,
        HashSet<QName> seenNames)
    {
        foreach (var param in stylesheet.Parameters)
        {
            if (seenNames.Add(param.Name))
            {
                globals.Add(new GlobalDeclaration
                {
                    Name = param.Name,
                    IsParam = true,
                    Select = param.Select,
                    Content = param.Content,
                    As = param.As,
                    OriginalDeclaration = param,
                    BaseUri = param.BaseUri,
                    Version = param.Version
                });
            }
        }

        foreach (var variable in stylesheet.Variables)
        {
            if (seenNames.Add(variable.Name))
            {
                globals.Add(new GlobalDeclaration
                {
                    Name = variable.Name,
                    IsParam = false,
                    Select = variable.Select,
                    Content = variable.Content,
                    As = variable.As,
                    OriginalDeclaration = variable,
                    BaseUri = variable.BaseUri,
                    Version = variable.Version,
                    PackageStylesheet = variable.PackageStylesheet
                });
            }
        }

        // Recursively collect from imports (lower precedence than importing stylesheet).
        // Later imports have higher precedence than earlier ones, so iterate in reverse.
        for (var i = stylesheet.Imports.Count - 1; i >= 0; i--)
        {
            CollectGlobalDeclarations(stylesheet.Imports[i], globals, seenNames);
        }
    }

    /// <summary>
    /// Builds a map of function names to the global variables they reference (transitively).
    /// </summary>
    private Dictionary<QName, HashSet<QName>> BuildFunctionDependencies()
    {
        var result = new Dictionary<QName, HashSet<QName>>();

        // First pass: collect direct dependencies for each function
        foreach (var func in _stylesheet.Functions.Values)
        {
            var collector = new DependencyCollector();

            // Walk the function body to find variable references
            foreach (var instruction in func.Body.Instructions)
            {
                CollectInstructionDependencies(instruction, collector);
            }

            result[func.Name] = new HashSet<QName>(collector.VariableRefs);
        }

        // Second pass: resolve transitive dependencies through function calls
        // (This is a simplified version - a full implementation would use fixed-point iteration)
        var changed = true;
        var maxIterations = 10; // Prevent infinite loops
        while (changed && maxIterations-- > 0)
        {
            changed = false;
            foreach (var func in _stylesheet.Functions.Values)
            {
                var collector = new DependencyCollector();
                foreach (var instruction in func.Body.Instructions)
                {
                    CollectInstructionDependencies(instruction, collector);
                }

                var currentDeps = result[func.Name];
                var originalCount = currentDeps.Count;

                // Add dependencies from called functions
                foreach (var calledFunc in collector.FunctionRefs)
                {
                    if (result.TryGetValue(calledFunc, out var calledDeps))
                    {
                        foreach (var dep in calledDeps)
                            currentDeps.Add(dep);
                    }
                }

                if (currentDeps.Count > originalCount)
                    changed = true;
            }
        }

        return result;
    }

    /// <summary>
    /// Collects variable and function references from an XSLT instruction.
    /// </summary>
    private static void CollectInstructionDependencies(XsltInstruction instruction, DependencyCollector collector)
    {
        switch (instruction)
        {
            case XsltValueOf valueOf when valueOf.Select != null:
                collector.Walk(valueOf.Select);
                break;
            case XsltCopyOf copyOf:
                collector.Walk(copyOf.Select);
                break;
            case XsltIf ifInstr:
                collector.Walk(ifInstr.Test);
                foreach (var child in ifInstr.Then.Instructions)
                    CollectInstructionDependencies(child, collector);
                break;
            case XsltForEach forEach:
                collector.Walk(forEach.Select);
                foreach (var child in forEach.Body.Instructions)
                    CollectInstructionDependencies(child, collector);
                break;
            case XsltChoose choose:
                foreach (var when in choose.When)
                {
                    collector.Walk(when.Test);
                    foreach (var child in when.Body.Instructions)
                        CollectInstructionDependencies(child, collector);
                }
                if (choose.Otherwise != null)
                {
                    foreach (var child in choose.Otherwise.Instructions)
                        CollectInstructionDependencies(child, collector);
                }
                break;
            case XsltSequence seq when seq.Select != null:
                collector.Walk(seq.Select);
                break;
                // Add more instruction types as needed
        }
    }

    /// <summary>
    /// Topologically sorts global declarations based on their dependencies.
    /// </summary>
    /// <summary>
    /// Matches a variable REFERENCE against the set of declared global names, rescuing the case
    /// where the two carry different interned <c>NamespaceId</c>s for the same namespace URI.
    /// </summary>
    /// <remarks>
    /// The reference is produced by the XPath parser and the declaration by the stylesheet
    /// parser. For an unprefixed name both sides use <c>NamespaceId.None</c> and the fast path
    /// matches; for a NAMESPACED name the ids can differ, the set lookup misses, and the
    /// dependency is never recorded. Nothing errors — the topological sort simply does not order
    /// the pair, so a global declared BEFORE the one it selects from is evaluated first and
    /// reads an unbound value. Observed as node kinds collapsing: comment() and element() came
    /// back as documents, attribute() as an empty string, namespace-node() as text.
    ///
    /// See QNameNamespaces, which exists because this identity trap had already cost several
    /// separate bugs.
    /// </remarks>
    private QName? ResolveGlobalRef(QName varRef, HashSet<QName> globalNames)
    {
        if (globalNames.Contains(varRef))
            return varRef;

        string? ResolveViaStylesheet(QName q)
            => !string.IsNullOrEmpty(q.Prefix)
               && _stylesheet.Namespaces.TryGetValue(q.Prefix, out var declared) ? declared : null;

        foreach (var candidate in globalNames)
        {
            if (QNameNamespaces.SameExpandedName(candidate, varRef, ResolveViaStylesheet))
                return candidate;
        }
        return null;
    }

    private static List<GlobalDeclaration> TopologicalSort(
        List<GlobalDeclaration> globals,
        Dictionary<QName, HashSet<QName>> dependencies)
    {
        var result = new List<GlobalDeclaration>();
        var visited = new HashSet<QName>();
        var visiting = new HashSet<QName>(); // For cycle detection
        // Use last-wins for any remaining duplicates (importing stylesheet takes precedence)
        var globalMap = new Dictionary<QName, GlobalDeclaration>();
        foreach (var g in globals)
            globalMap[g.Name] = g;

        void Visit(GlobalDeclaration global)
        {
            if (visited.Contains(global.Name))
                return;

            if (visiting.Contains(global.Name))
            {
                // Circular dependency detected - just continue
                // XSLT spec says this is a static error, but we'll handle it gracefully
                return;
            }

            visiting.Add(global.Name);

            // Visit dependencies first
            if (dependencies.TryGetValue(global.Name, out var deps))
            {
                foreach (var depName in deps)
                {
                    if (globalMap.TryGetValue(depName, out var depGlobal))
                        Visit(depGlobal);
                }
            }

            visiting.Remove(global.Name);
            visited.Add(global.Name);
            result.Add(global);
        }

        foreach (var global in globals)
            Visit(global);

        return result;
    }

    /// <summary>
    /// Reader settings for every XML document read from outside the transformation: the principal
    /// source (as a tree and streamed), fn:doc and document(), fn:parse-xml and
    /// fn:parse-xml-fragment, xsl:source-document (as a tree and streamed), the principal source
    /// given as text to <c>TransformRawAsync</c>, and a global context document given as text. One
    /// method, so that these paths cannot differ again (xslt#627). A caller may add what its reader
    /// needs besides (<c>Async</c>, an entity policy).
    /// </summary>
    /// <remarks>
    /// XSLT needs the internal DTD subset: entity references, and the attribute declarations
    /// that make <c>id()</c> and IDREF work. So DTDs are parsed rather than prohibited, with two
    /// limits:
    /// <list type="bullet">
    ///   <item><c>XmlResolver = null</c> — no external DTD or entity is ever fetched. Only the
    ///   internal subset is honoured.</item>
    ///   <item><c>MaxCharactersFromEntities</c> — at most 1,000,000 characters from entity
    ///   expansion in one document.</item>
    /// </list>
    /// </remarks>
    internal static XmlReaderSettings CreateSourceReaderSettings() => new()
    {
        DtdProcessing = DtdProcessing.Parse,
        MaxCharactersFromEntities = 1_000_000,
        XmlResolver = null,
    };

    /// <summary>
    /// Reads an XML document from outside the transformation into a DOM, as the principal source
    /// is read (<see cref="CreateSourceReaderSettings"/>): fn:doc and document(), fn:parse-xml and
    /// fn:parse-xml-fragment, xsl:source-document, the principal source given as text to
    /// <c>TransformRawAsync</c>, a global context document given as text. The reader applies XML 1.0
    /// attribute-value normalization (§3.3.3: a newline or tab in an attribute value is a space)
    /// and end-of-line handling (§2.11); <see cref="XmlDocument.LoadXml"/> reads with an
    /// <see cref="XmlTextReader"/> that does neither, and with the .NET default entity limit, so
    /// these documents kept them where the principal source did not (xslt#627). Not for markup this
    /// processor wrote itself, which a re-parse reads back as written.
    /// </summary>
    internal static XmlDocument LoadExternalXml(string xml)
    {
        var doc = new XmlDocument { PreserveWhitespace = true };
        using var sr = new System.IO.StringReader(xml);
        using var reader = XmlReader.Create(sr, CreateSourceReaderSettings());
        doc.Load(reader);
        return doc;
    }

    /// <summary>
    /// Transforms an XML string using the stylesheet.
    /// </summary>

    public Task<string> TransformAsync(string xmlSource, XsltTransformOptions? options = null)
        => RunInImplicitTimezone(options, () => TransformOnCurrentStackAsync(xmlSource, options));

    private async Task<string> TransformOnCurrentStackAsync(string xmlSource, XsltTransformOptions? options)
    {
        EnsureStrictStreamability(options);
        ArgumentNullException.ThrowIfNull(xmlSource);
        // Strip leading BOM character (U+FEFF) — XmlDocument.LoadXml rejects it
        if (xmlSource.Length > 0 && xmlSource[0] == '\uFEFF')
            xmlSource = xmlSource[1..];

        // Check if initial mode is streamable — if so, use streaming execution.
        // Exception: when the document-node template (match="/") that would drive the
        // streaming pass contains content we cannot drive off the live reader at the
        // document level (xsl:fork / xsl:for-each-group with group-by — no streaming
        // dispatch), the forward pass would evaluate group-by against an empty synthetic
        // document and emit nothing. Materialize the whole input and run the in-memory
        // engine instead, which evaluates group-by correctly.
        //
        // Exception 2: when the invocation entry point is an initial template (or an
        // auto-detected xsl:initial-template invoked with no source document), the streamed
        // input does NOT belong to the document-node dispatch at all — it belongs to an
        // xsl:source-document instruction INSIDE the called template, which SourceDocumentAsync
        // streams (and where a deferred XTSE3430 streamability error is surfaced). Taking the
        // document-level streaming fast path here would silently skip the initial template,
        // shallow-copy the synthetic empty document, and drop any deferred streamability error.
        // Fall through to the XdmNode dispatch so the initial template runs.
        bool entryIsInitialTemplate = options?.InitialTemplate != null
            || options?.InitialFunction != null
            || (options?.HasSourceDocument == false
                && NoInitialMatchSelection(options) && _stylesheet.NamedTemplates.Keys.Any(IsDefaultInitialTemplate));
        var initialModeKey = EffectiveInitialMode(options?.InitialMode);
        if (options != null)
        {
            options.SourceIsStreamed = SourceIsStreamedInput(options, entryIsInitialTemplate);
            // Before the input is read: a streamed source cannot satisfy use="required".
            if (options.SourceIsStreamed)
                EnforceGlobalContextItem(options);
        }
        // DisableStreaming: the caller asked for tree evaluation (the CLI's --no-stream). Without
        // it a streamable initial mode always took the streaming pass here, so --no-stream changed
        // nothing (xslt#295).
        if (options?.DisableStreaming != true
            && options?.SourceValidation is not (Ast.ValidationMode.Strict or Ast.ValidationMode.Lax)
            && _stylesheet.Modes.TryGetValue(initialModeKey, out var initialModeDecl) && initialModeDecl.Streamable
            && !entryIsInitialTemplate
            // A supplied match selection is a tree in memory: there is no streamed input, and the
            // streaming pass would stream the placeholder in its place.
            && NoInitialMatchSelection(options)
            && StreamingPassAnswersRight(options))
        {
            return await TransformStreamingAsync(xmlSource, options).ConfigureAwait(false);
        }
        // The input of a streamable initial mode is read into memory: why, to the warning
        // listener, or phx:XTSE9430 under the strict check (xslt#582).
        ReportReadingWhole(WhyTheInputIsReadWhole(options, entryIsInitialTemplate), options);

        // (see CreateSourceReaderSettings for the DTD/entity posture)
        // Parse the XML to an XdmNode tree
        // PreserveWhitespace must be true BEFORE LoadXml to preserve whitespace-only text nodes
        var doc = new XmlDocument { PreserveWhitespace = true };
        // Use XmlReader with base URI when a source document URI is provided,
        // so XmlNode.BaseURI is populated for document() relative URI resolution.
        {
            using var sr = new System.IO.StringReader(xmlSource);
            // Both branches must read the DTD. They did not: with a source URI the document
            // parsed its internal subset, without one it went through XmlDocument.LoadXml,
            // which prohibits DTDs outright — so the same document succeeded or failed on
            // whether a URI happened to be supplied. 12 conformance cases, including the two
            // DocBook ones, failed with "For security reasons DTD is prohibited".
            using var reader = XmlReader.Create(sr, CreateSourceReaderSettings(),
                options?.SourceDocumentUri?.AbsoluteUri ?? string.Empty);
            doc.Load(reader);
        }

        // XInclude 1.0 (opt-in): expand xi:include in the principal source before it becomes
        // XDM. A source base URI is required so relative hrefs resolve; the fixup stamps
        // xml:base on included content so base-uri() reflects the origin file (W3C base-uri-052).
        if (options?.ExpandXInclude == true)
        {
            var xiBaseUri = options.SourceDocumentUri ?? options.BaseUri
                ?? throw new XsltException(
                    "ExpandXInclude requires a source base URI. Provide SourceDocumentUri "
                    + "(XsltTransformer.SetSourceDocumentUri) so relative xi:include hrefs resolve.");
            try
            {
                var xiOptions = new PhoenixmlDb.Core.Xml.XIncludeOptions
                {
                    Enabled = true,
                    AllowRemote = options.AllowRemoteXInclude,
                    Resolver = options.XIncludeResolver,
                };
                // Under a resource policy, what the source document includes is read under it:
                // from the host's resolver, or a file the policy allows. Core's own resolver
                // knows no policy.
                if (options.ResourcePolicy is { } xiPolicy)
                    xiOptions = PhoenixmlDb.XQuery.Security.PolicyXIncludeResolver.Guard(xiOptions, xiPolicy);
                PhoenixmlDb.Core.Xml.XIncludeProcessor.Expand(doc, xiBaseUri, xiOptions);
            }
            catch (PhoenixmlDb.Core.Xml.XIncludeException xie)
            {
                throw new XsltException(
                    $"XInclude expansion of the source document failed: {xie.Message}", xie);
            }
        }

        var nodeStore = new XdmInMemoryStore();
        XdmDocument xdmDoc;
        using (nodeStore.ParsedDocument()) // the principal source: a parsed document (xslt#542)
            xdmDoc = ValidatedSource(doc, nodeStore, options) ?? ConvertToXdm(doc, nodeStore, options?.SourceDocumentUri?.ToString());

        // Resolve namespace URIs in patterns to NamespaceIds
        _templateIndex.ResolvePatternNamespaces(StylesheetParser.ResolveNamespaceUri);

        // Resolve namespaces in xsl:key match patterns
        foreach (var keyDef in _stylesheet.Keys.Values)
        {
            TemplateIndex.ResolveNamespacesInPattern(keyDef.Match, StylesheetParser.ResolveNamespaceUri);
            if (keyDef.OtherDefinitions != null)
            {
                foreach (var other in keyDef.OtherDefinitions)
                    TemplateIndex.ResolveNamespacesInPattern(other.Match, StylesheetParser.ResolveNamespaceUri);
            }
        }

        // Resolve namespaces in accumulator rule match patterns
        foreach (var acc in _stylesheet.Accumulators.Values)
        {
            foreach (var rule in acc.Rules)
                TemplateIndex.ResolveNamespacesInPattern(rule.Match, StylesheetParser.ResolveNamespaceUri);
        }

        // Resolve namespaces in strip-space/preserve-space NameTests
        foreach (var decl in _stylesheet.StripSpace)
            decl.Test.ResolveNamespace(StylesheetParser.ResolveNamespaceUri);
        foreach (var decl in _stylesheet.PreserveSpace)
            decl.Test.ResolveNamespace(StylesheetParser.ResolveNamespaceUri);

        // Apply xsl:strip-space declarations
        if (_stylesheet.StripSpace.Count > 0)
        {
            StripWhitespaceNodes(xdmDoc, _stylesheet.StripSpace, _stylesheet.PreserveSpace, nodeStore);
        }

        // If SourceSelect is specified, navigate to the selected node
        XdmNode sourceNode = xdmDoc;
        if (options?.SourceSelect != null)
        {
            var selected = NavigateSourceSelect(xdmDoc, options.SourceSelect, nodeStore);
            if (selected != null)
            {
                sourceNode = selected;
            }
            else
            {
                // Selected node not found (e.g., stripped whitespace text node) — treat as absent context
                options.HasSourceDocument = false;
            }
        }

        return await TransformAsync(sourceNode, options, nodeStore).ConfigureAwait(false);
    }

    /// <summary>
    /// The initial mode of a transformation (XSLT 3.0 §2.3.3): the mode requested, with
    /// <c>#default</c> as the stylesheet's default mode and <c>#unnamed</c> as the unnamed mode;
    /// when none is requested, the default mode of the stylesheet, or the unnamed mode when it
    /// declares none. The raw, initial-item and streamed routes and the accumulators of the
    /// source took the unnamed mode when none was requested, and so did a transformation from
    /// the global context item, as in 3.2.0: its route can now be reached from fn:transform.
    /// </summary>
    internal static QName EffectiveInitialMode(XsltStylesheet stylesheet, QName? requested)
    {
        var mode = requested is null || requested.Value.LocalName == "#default" ? stylesheet.DefaultMode : requested;
        return mode is not { } named || named.LocalName is "#unnamed" or "#default"
            ? new QName(NamespaceId.None, "")
            : named;
    }

    private QName EffectiveInitialMode(QName? requested) => EffectiveInitialMode(_stylesheet, requested);

    /// <summary>
    /// XTDE0045 for a requested initial mode that the stylesheet does not use, or that is not
    /// eligible as an initial mode, on every route. Only the route that applies templates to a
    /// source tree checked it: the raw and initial-item routes ran with a mode the stylesheet
    /// does not have. The default mode (#unnamed, #default, or the one the stylesheet names) is
    /// not checked, as the error applies to modes other than the default mode.
    /// </summary>
    private void RequireEligibleInitialMode(QName? requested)
    {
        if (requested is not { } m)
            return;
        var isDefaultMode = m.LocalName is "#unnamed" or "#default" or ""
            || m.Equals(_stylesheet.DefaultMode);
        if (isDefaultMode)
            return;
        // A mode is "used" if a template explicitly declares it (not just #all) or if it is
        // declared via xsl:mode.
        if (!_templateIndex.IsModeExplicitlyUsed(m) && !_stylesheet.Modes.ContainsKey(m))
            throw new XsltException($"XTDE0045: The initial mode '{m.LocalName}' is not a mode used in the stylesheet");

        // A mode explicitly exposed as private (via xsl:expose) is not eligible as an initial
        // mode. This covers implicit modes (declared-modes="false") that never appear in
        // _stylesheet.Modes but were matched by a wildcard/name expose with visibility="private".
        // An implicitly-private mode (never named by an expose) remains eligible. See W3C
        // package-001j.
        if (_stylesheet.ExplicitlyExposedPrivateModes.Contains(m))
            throw new XsltException($"XTDE0045: The initial mode '{m.LocalName}' is not eligible as an initial mode (it is explicitly exposed as private)");

        // A mode is eligible as initial mode only if it has public or final visibility, or it is
        // the default mode of the package. In a package, a top-level xsl:mode with no explicit
        // visibility defaults to PRIVATE (the shared ParseVisibility default of public covers
        // only non-package modules), so such modes are ineligible unless named in @default-mode.
        // See W3C mode-1705b and mode-1714err.
        if (_stylesheet.Modes.TryGetValue(m, out var modeDecl))
        {
            var effectiveVisibility = modeDecl.VisibilityAttr == null && _stylesheet.IsPackage
                ? Ast.Visibility.Private
                : modeDecl.Visibility;
            if (effectiveVisibility is Ast.Visibility.Private)
                throw new XsltException($"XTDE0045: The initial mode '{m.LocalName}' is not eligible as an initial mode (it has private visibility)");
        }
    }

    /// <summary>
    /// The template that runs when none is named: <c>xsl:initial-template</c>, in the XSLT
    /// namespace. A template named <c>initial-template</c> in any namespace was run.
    /// </summary>
    private static bool IsDefaultInitialTemplate(QName name)
        => name.Namespace == NamespaceId.Xslt && name.LocalName == "initial-template";

    /// <summary>
    /// No initial match selection is supplied: only then does <c>xsl:initial-template</c> run by
    /// default. It ran before a supplied selection was applied.
    /// </summary>
    private static bool NoInitialMatchSelection(XsltTransformOptions? options)
        => options is null || (options.InitialModeSelect == null && options.InitialModeSelectValue == null);

    /// <summary>
    /// Returns true when <paramref name="initialMode"/> (or the default mode, when null)
    /// resolves to a declared streamable mode in the loaded stylesheet. Used by the facade
    /// to decide whether the streaming fast path applies.
    /// </summary>
    internal bool IsInitialModeStreamable(QName? initialMode = null)
    {
        var key = EffectiveInitialMode(initialMode);
        return _stylesheet.Modes.TryGetValue(key, out var mode) && mode.Streamable;
    }

    /// <summary>
    /// Streams an XML input from an <see cref="XmlReader"/> through the stylesheet and
    /// writes the serialized result incrementally to <paramref name="output"/>. Only valid
    /// when the stylesheet's initial mode is streamable; otherwise throws.
    /// </summary>
    /// <remarks>
    /// Cancellation is not transactional: if the caller cancels mid-stream, partial output
    /// already delivered to <paramref name="output"/> is not recoverable. Post-processing
    /// of the result (indentation, XML declaration, doctype, BOM, escape-uri-attributes)
    /// requires the full output buffer and is NOT applied on this path — the raw
    /// per-event serialized output is what reaches the caller's writer.
    /// </remarks>
    public Task TransformAsync(XmlReader input, TextWriter output, XsltTransformOptions? options = null)
        => RunInImplicitTimezone(options, () => TransformOnCurrentStackAsync(input, output, options));

    /// <summary>
    /// Runs the body of the rule for the document node with its output kept back from the
    /// caller's writer until it has ended. The body may have an element open around the
    /// instruction that reads the input (&lt;out&gt;&lt;xsl:for-each select="root/item"&gt;), and what is
    /// written in an open element is not yet in its place: sent on at each event it reached
    /// the writer ahead of the element, <c>1;2;&lt;out/&gt;</c> for <c>&lt;out&gt;1;2;&lt;/out&gt;</c>.
    /// </summary>
    private static async ValueTask ExecuteHoldingOutputAsync(DefaultXsltExecutionContext context, XsltSequenceConstructor body)
    {
        context._streamingOutputHeld++;
        try
        {
            await body.ExecuteAsync(context).ConfigureAwait(false);
        }
        finally
        {
            context._streamingOutputHeld--;
        }
    }

    /// <summary>
    /// Whether the source of this transformation is the streamed input of a streamable initial
    /// mode, so that it is not the global context item (XSLT 3.0 §2.3.2; §2.3.3 Note). That is the
    /// case unless the caller asked for tree evaluation (<see cref="XsltTransformOptions.DisableStreaming"/>)
    /// or started at a named template or a function, where the source is the global context item
    /// and not an initial match selection. It does not depend on whether the engine then streams
    /// the input or reads it into a tree.
    /// </summary>
    private bool SourceIsStreamedInput(XsltTransformOptions options, bool entryIsInitialTemplate)
        => !options.DisableStreaming
            && !entryIsInitialTemplate
            && NoInitialMatchSelection(options)
            && IsInitialModeStreamable(options.InitialMode);

    /// <summary>Pushes the focus for global variables: <paramref name="item"/>, or an absent focus.</summary>
    private static void PushGlobalFocus(DefaultXsltExecutionContext context, object? item)
    {
        if (item != null)
            context.PushContextItem(item, 1, 1);
        else
            context.PushContextItem(PhoenixmlDb.XQuery.Execution.QueryExecutionContext.AbsentFocus, 0, 0);
    }

    /// <summary>
    /// XTTE0590 when the global context item does not match the type that
    /// <c>xsl:global-context-item as=</c> declares. Nothing to check when there is no global
    /// context item.
    /// </summary>
    private void CheckGlobalContextItemType(object? item, XdmInMemoryStore? nodeStore)
    {
        if (_stylesheet.GlobalContextItemAs == null || item == null)
            return;
        var typeMatches = XQuery.Execution.TypeCastHelper.MatchesSequenceItemType(item, _stylesheet.GlobalContextItemAs);

        // Additional check for document-node(element(name))
        if (typeMatches && _stylesheet.GlobalContextItemAs.DocumentElementName != null
            && item is XdmDocument gciDoc)
        {
            // Resolve document element via node store
            XdmElement? docElem = null;
            if (nodeStore != null)
            {
                docElem = gciDoc.Children
                    .Select(id => nodeStore.GetNode(id))
                    .OfType<XdmElement>()
                    .FirstOrDefault();
            }

            if (docElem == null || docElem.LocalName != _stylesheet.GlobalContextItemAs.DocumentElementName)
                typeMatches = false;
        }

        if (!typeMatches)
            throw new XsltException("XTTE0590: The global context item does not match the required type declared by xsl:global-context-item");
    }

    /// <summary>
    /// Whether the streaming pass from the document node gives the right result for this
    /// stylesheet. Where it does not, the input is read whole and the tree engine answers.
    /// </summary>
    private bool StreamingPassAnswersRight(XsltTransformOptions? options) => WhyThePassCannotAnswer(options) is null;

    private async Task TransformOnCurrentStackAsync(XmlReader input, TextWriter output, XsltTransformOptions? options)
    {
        EnsureStrictStreamability(options);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(output);

        var initialModeKey = EffectiveInitialMode(options?.InitialMode);
        if (!_stylesheet.Modes.TryGetValue(initialModeKey, out var initialModeDecl) || !initialModeDecl.Streamable)
            throw new XsltException(
                "TransformAsync(XmlReader, TextWriter) requires a streamable initial mode. " +
                "For non-streaming transforms use TransformAsync(string) or TransformAsync(XdmNode).");

        // Before the input is read or output is written: a streamed source cannot satisfy
        // xsl:global-context-item use="required".
        if (options != null)
        {
            options.SourceIsStreamed = SourceIsStreamedInput(
                options, options.InitialTemplate != null || options.InitialFunction != null);
            if (options.SourceIsStreamed)
                EnforceGlobalContextItem(options);
        }

        // The same decision the overloads that take the input as text make. This one made
        // none: it sent every stylesheet to the streaming pass, so a rule for the document node
        // that the pass cannot answer (a body that is not of a proven shape, a rule that reads
        // outside its match) gave a wrong result here with no error, where the same stylesheet
        // on the same input as text was right. The input is read whole for such a stylesheet,
        // and for an entry at a named template or a function, which does not start at the
        // document node at all.
        // A source to be validated is validated as a tree, as the overloads that take the input
        // as text do: the streaming pass reads the input unvalidated, so a schema-aware rule saw
        // no type annotations (W3C si-apply-templates-012, once the TextReader overloads streamed).
        if (options?.DisableStreaming == true
            || options?.InitialTemplate != null || options?.InitialFunction != null
            || options?.SourceValidation is Ast.ValidationMode.Strict or Ast.ValidationMode.Lax
            || !StreamingPassAnswersRight(options))
        {
            var text = new StringBuilder();
            var settings = new XmlWriterSettings { OmitXmlDeclaration = true, Async = true, ConformanceLevel = ConformanceLevel.Auto };
            var copy = XmlWriter.Create(text, settings);
            await using (copy.ConfigureAwait(false))
            {
                await copy.WriteNodeAsync(input, defattr: false).ConfigureAwait(false);
            }
            await output.WriteAsync(await TransformOnCurrentStackAsync(text.ToString(), options).ConfigureAwait(false))
                .ConfigureAwait(false);
            return;
        }

        var outputBuilder = new StringBuilder();
        await TransformStreamingCoreAsync(input, outputBuilder, output, options).ConfigureAwait(false);
    }

    /// <summary>
    /// Transforms an XML string using streaming execution (XmlReader-based forward pass).
    /// Used when the initial mode is declared as streamable="yes".
    /// </summary>
    private async Task<string> TransformStreamingAsync(string xmlSource, XsltTransformOptions? options)
    {
        _runtimeCharacterMaps.Clear();
        using var stringReader = new System.IO.StringReader(xmlSource);
        var settings = CreateSourceReaderSettings();
        settings.Async = true;
        using var xmlReader = XmlReader.Create(stringReader, settings,
            options?.SourceDocumentUri?.AbsoluteUri ?? "");
        var sb = new StringBuilder();
        await TransformStreamingCoreAsync(xmlReader, sb, outputSink: null, options).ConfigureAwait(false);
        return sb.ToString();
    }

    /// <summary>
    /// True once the principal input has been read by the streaming pass. False when the input
    /// was read whole into a tree, which happens for a stylesheet that the streaming pass cannot
    /// answer, for an entry at a named template or a function, and for DisableStreaming.
    /// </summary>
    internal bool StreamedPrincipalInput { get; private set; }

    /// <summary>
    /// Core streaming pass shared by <see cref="TransformStreamingAsync(string, XsltTransformOptions?)"/>
    /// and <see cref="TransformAsync(XmlReader, TextWriter, XsltTransformOptions?)"/>. The caller
    /// owns the <see cref="XmlReader"/> lifetime and the result <see cref="StringBuilder"/>.
    /// When <paramref name="outputSink"/> is non-null, the execution context drains the builder
    /// to the sink at each event boundary; result post-processing (which requires the full
    /// buffer) is then skipped because it cannot apply to an incrementally-delivered stream.
    /// </summary>
    private async Task TransformStreamingCoreAsync(
        XmlReader inputReader,
        StringBuilder outputBuilder,
        TextWriter? outputSink,
        XsltTransformOptions? options)
    {
        StreamedPrincipalInput = true;
        options ??= new XsltTransformOptions();

        // Streaming is invoked with an XML source document, so mark it as present.
        // This ensures xsl:global-context-item use="required" validation passes
        // and use="absent" correctly rejects the invocation.
        options.HasSourceDocument = true;

        var nodeStore = new XdmInMemoryStore();
        _templateIndex.ResolvePatternNamespaces(StylesheetParser.ResolveNamespaceUri);

        // Resolve namespaces in key match patterns
        foreach (var keyDef in _stylesheet.Keys.Values)
        {
            TemplateIndex.ResolveNamespacesInPattern(keyDef.Match, StylesheetParser.ResolveNamespaceUri);
            if (keyDef.OtherDefinitions != null)
            {
                foreach (var other in keyDef.OtherDefinitions)
                    TemplateIndex.ResolveNamespacesInPattern(other.Match, StylesheetParser.ResolveNamespaceUri);
            }
        }

        // Resolve namespaces in accumulator rule match patterns
        foreach (var acc in _stylesheet.Accumulators.Values)
        {
            foreach (var rule in acc.Rules)
                TemplateIndex.ResolveNamespacesInPattern(rule.Match, StylesheetParser.ResolveNamespaceUri);
        }

        // Resolve namespaces in strip-space/preserve-space NameTests
        foreach (var decl in _stylesheet.StripSpace)
            decl.Test.ResolveNamespace(StylesheetParser.ResolveNamespaceUri);
        foreach (var decl in _stylesheet.PreserveSpace)
            decl.Test.ResolveNamespace(StylesheetParser.ResolveNamespaceUri);

        // Create a synthetic document node for the context
        var syntheticDocId = nodeStore.NextId();
        var syntheticDoc = new XdmDocument
        {
            StringValueResolver = nodeStore.StringValueResolver,
            Id = syntheticDocId,
            Document = new DocumentId(0),
            Children = [],
            DocumentUri = options.SourceDocumentUri?.AbsoluteUri
        };
        nodeStore.Register(syntheticDoc);

        // TODO(#143 Task 1.3 — synthetic-empty sink guard, deferred): this synthetic empty
        // document node is the LEGITIMATE striding context for the streaming pass; the document
        // node template body drives the stream via subscriptions/watchers/apply-templates rather
        // than by evaluating a select against this node, so an empty evaluation result here is
        // normally CORRECT, not a collapse. The 013-sibling "silent empty" bug is a
        // guaranteed-streamable docNodeTemplate body that is NOT dispatched and instead evaluates
        // its select against this empty node. Distinguishing that regression from the many
        // correct empty-evaluations requires threading the docNodeTemplate's StreamingPlanner.Plan
        // classification into every EvaluateAsync-against-syntheticDoc call site (a broad change).
        // The document-level whole-input-buffer dispatch (DocNodeTemplateReadWholeCause,
        // gated below) already routes such bodies away from this node. The invariant is enforced
        // at the in-template text-only-copy sink (OwningConstructIsGuaranteedStreamable guard); the
        // document-level synthetic-empty guard is deferred to the executor-parity phase where Plan
        // becomes authoritative at the document level and the empty-eval sites collapse to one.

        var context = new DefaultXsltExecutionContext(
            _stylesheet,
            _templateIndex,
            syntheticDoc,
            outputBuilder,
            options,
            nodeStore);
        context.Owner = this;

        // Wrapped so fn:has-children() can look one event ahead invisibly (BUGS #92), and so
        // whitespace that xsl:strip-space removes never reaches any consumer of the stream. Not
        // disposed here: the caller owns the underlying reader, and the wrapper holds nothing.
        if (inputReader is not PeekableXmlReader)
            inputReader = new PeekableXmlReader(inputReader, context.BuildStreamingWhitespaceStripper());

        // Attach the optional external sink BEFORE global initialization and the streaming
        // pass so DrainStreamingOutputAsync at every event boundary flushes incrementally
        // and bounds peak buffered output.
        context._streamingOutputSink = outputSink;

        // A result written to the caller's writer goes through the serialization steps a piece at
        // a time (indentation, doctype, character maps, ...), as a whole result does at its end:
        // they were all skipped (xslt#575). JSON, adaptive and CSV results are collected and
        // serialized whole at the end (FinalizeJsonOutputAsync), so they keep the writer itself.
        StreamedResultFinalizer? finalizer = null;
        var sinkDecl = _stylesheet.PrincipalOutput;
        if (outputSink != null && sinkDecl?.EffectiveMethod is not (OutputMethod.Json or OutputMethod.Adaptive or OutputMethod.Csv))
        {
            finalizer = new StreamedResultFinalizer(this, sinkDecl, context.PrincipalOutputCharacterMaps, context.AllowedOutputMethods,
                StreamedResultFinalizer.KeepsWhole(sinkDecl, _stylesheet), outputSink, options.CancellationToken)
            {
                Markup = options.KeepResultMarkup ? new StringBuilder() : null,
            };
            context._streamingOutputSink = finalizer;
        }

        // In streaming mode the streamed source is not the global context item (XSLT 3.0
        // §2.3.2): global variables are evaluated with the separate global context item that the
        // caller supplied, or with an absent focus. The streaming processor provides per-node
        // context during execution.
        options.SourceIsStreamed = true;
        var globalFocus = ResolveGlobalContextItem(options, nodeStore, context);
        PushGlobalFocus(context, globalFocus);

        await InitializeGlobalsInDependencyOrderAsync(context, outputBuilder).ConfigureAwait(false);

        context.PopContextItem();

        // Bind initial parameters as global variables
        BindExternalParameters(context, options);

        // XTDE0050: Check that all required global parameters have been supplied
        foreach (var param in _stylesheet.Parameters)
        {
            if (param.Required && !options.InitialParameters.ContainsKey(param.Name))
                throw new XsltException($"XTDE0050: Required parameter ${param.Name.LocalName} was not supplied");
        }

        // xsl:global-context-item enforcement (same as non-streaming path)
        EnforceGlobalContextItem(options);
        CheckGlobalContextItemType(globalFocus, nodeStore);

        // Resolve applicable accumulators for the streaming pass
        var streamingAccumulators = _stylesheet.Accumulators.Count > 0
            ? _stylesheet.Accumulators.Values.ToList()
            : null;

        // For JSON/Adaptive/CSV output, mirror the non-streaming TransformAsync path:
        // collect top-level items via the sequence accumulator so xsl:map/xsl:array
        // build typed XDM values that FinalizeJsonOutput serializes once at the end.
        // Without this, top-level CreateMapAsync sees a null accumulator and falls
        // through to its adaptive-text branch (unquoted string values, no indent).
        // Reported by Martin Honnen against streamed JSON output.
        var streamingPrincipalOutput = _stylesheet.PrincipalOutput;
        var isStreamingJsonOutput = streamingPrincipalOutput?.EffectiveMethod is OutputMethod.Json or OutputMethod.Adaptive or OutputMethod.Csv;
        if (isStreamingJsonOutput)
            context.BeginSequenceCollection();

        // Document-node template dispatch (XSLT 3.0 §6.6.1): before the streaming
        // crawl reaches the root element, the document node (/) must be offered to
        // user templates. The streaming processor's event loop starts at the first
        // ELEMENT event and so never dispatches the document node — without this,
        // a global <xsl:template match="/"> never fires and the built-in document
        // rule (recurse into children → text-only output) runs instead.
        //
        // If a user template matches the synthetic document node, execute its body
        // using the same subscription mechanism the xsl:source-document streamable
        // path uses: scan the body for streamable xsl:for-each subscriptions /
        // consuming watchers, build the processor with them, and (when the body has
        // no xsl:apply-templates) run the forward pass in subscription-dispatch-only
        // mode so the for-each bodies dispatch per matching element while the default
        // template machinery stays inert. When NO user template matches, fall through
        // to the original behavior so existing streaming stylesheets are unaffected.
        XsltTemplate? docNodeTemplate;
        using (var mc = context.AcquireMatchContext())
            docNodeTemplate = _templateIndex.FindMatchingTemplate(syntheticDoc, EffectiveInitialMode(options.InitialMode), mc.Value);

        if (docNodeTemplate != null)
        {
            var scanner = new StreamingExpressionScanner();
            var scanResult = scanner.ScanWithSubscriptions(docNodeTemplate.Body);
            var docWatchers = scanResult.Watchers.Count > 0 ? scanResult.Watchers : null;
            var docSubscriptions = scanResult.Subscriptions.Count > 0 ? scanResult.Subscriptions : null;

            bool bodyHasApplyTemplates = ContentContainsApplyTemplatesStreaming(docNodeTemplate.Body);

            // Subscription-dispatch-only: the body drives the stream through scanned
            // for-each subscriptions (or carries no streaming consumption at all, e.g.
            // a body that only constructs literal result elements). In either case the
            // default per-element template machinery must stay inert during the pass.
            bool subscriptionOnly = !bodyHasApplyTemplates;

            var docProcessor = new StreamingXmlProcessor(
                _stylesheet, _templateIndex, context, nodeStore, EffectiveInitialMode(options.InitialMode),
                streamingAccumulators, docWatchers, docSubscriptions, subscriptionOnly)
            {
                DocumentUri = options.SourceDocumentUri?.AbsoluteUri,
            };

            // Expose the document node as the focus so the body's grounded expressions
            // (and the subscription path matchers, which are relative to /) resolve
            // against the document being streamed.
            context.PushContextItem(syntheticDoc, 1, 1);
            var savedDocProcessor = context._activeStreamingProcessor;
            var savedDocReader = context._activeStreamingReader;
            var savedDocCt = context._activeStreamingCancellationToken;
            var savedDocWatchers = context._activeStreamWatchers;
            var savedDocDocument = context._activeStreamingDocument;
            context._activeStreamingDocument = syntheticDoc;
            context._activeStreamingProcessor = docProcessor;
            context._activeStreamingReader = inputReader;
            context._activeStreamingCancellationToken = options.CancellationToken;
            context._activeStreamWatchers = docWatchers;
            // A for-each that is wrapped in a construction (a literal result element, xsl:copy,
            // a variable) must run inside the LINEAR execution of the body, so that what is
            // around it is written around its result: it hands off to the live reader where it
            // stands. The forward-pass dispatch below runs only the for-each bodies and never the
            // body itself, so <out><xsl:for-each select="root/item">…</xsl:for-each></out> lost
            // its <out> (xslt#343). xsl:source-document makes the same choice.
            bool allInlineDriven = docSubscriptions != null && docWatchers == null
                && docSubscriptions.All(s => s.InlineDriven);
            try
            {
                if (subscriptionOnly && !allInlineDriven)
                {
                    // The body's for-each subscriptions are dispatched per matching
                    // element during the forward pass; bodies with no streaming
                    // consumption (literal-only) execute once before the drain. Mirror
                    // the source-document subscription-only path: clear the active
                    // processor/reader so the body's own evaluation doesn't re-trigger
                    // streaming, run any grounded body instructions, then stream.
                    context._activeStreamingProcessor = null;
                    context._activeStreamingReader = null;

                    if (docSubscriptions == null
                        && (docWatchers != null || StreamedBodyShape.IsAnsweredAfterThePass(docNodeTemplate.Body, _stylesheet)))
                    {
                        // The same holds for accumulator-after() of the document node, which
                        // has its value once the pass has reached the end (xslt#461).
                        // Consuming aggregates (sum(//x), count(//*), …): the forward pass
                        // FIRST, so the watchers have seen the document, THEN the body, which
                        // reads their results — the order the xsl:source-document path uses.
                        // This was handled as a literal-only body and run BEFORE the pass,
                        // against watchers that had seen nothing: under a streamable mode,
                        // <xsl:value-of select="count(//PRICE)"/> in match="/" gave 0 and
                        // sum(//PRICE) gave nothing, whatever the input held.
                        await docProcessor.ProcessAsync(inputReader, options.CancellationToken).ConfigureAwait(false);
                        await ExecuteHoldingOutputAsync(context, docNodeTemplate.Body).ConfigureAwait(false);
                    }
                    else
                    {
                        var bodyReadTheInput = false;
                        if (docSubscriptions == null)
                        {
                            // Literal-only body (e.g. match="/" producing <ROOTRAN/>):
                            // execute once; the forward pass below merely drains the reader
                            // in dispatch-only mode without firing built-in templates.
                            // With the reader, and without the processor: xsl:copy-of of the whole
                            // document sends the input on from the reader, and found none here,
                            // so it copied a document node with no children. xsl:source-document
                            // runs such a body the same way.
                            context._activeStreamingReader = inputReader;
                            try
                            {
                                await ExecuteHoldingOutputAsync(context, docNodeTemplate.Body).ConfigureAwait(false);
                            }
                            finally
                            {
                                context._activeStreamingReader = null;
                            }
                            // A body that read the input itself (xsl:iterate over a path,
                            // xsl:copy-of of the document) has taken what it wanted. What it left
                            // after an xsl:break is not wanted, and is not read: that is what
                            // the break is for in a large file.
                            bodyReadTheInput = inputReader.ReadState != System.Xml.ReadState.Initial;
                        }

                        if (!bodyReadTheInput)
                            await docProcessor.ProcessAsync(inputReader, options.CancellationToken).ConfigureAwait(false);
                    }
                }
                else
                {
                    // The body contains xsl:apply-templates, or every for-each in it is wrapped:
                    // executing it triggers the streaming processor through the active-processor
                    // handle, exactly as the source-document path does.
                    await ExecuteHoldingOutputAsync(context, docNodeTemplate.Body).ConfigureAwait(false);
                }
            }
            finally
            {
                context._activeStreamingProcessor = savedDocProcessor;
                context._activeStreamingReader = savedDocReader;
                context._activeStreamingCancellationToken = savedDocCt;
                context._activeStreamWatchers = savedDocWatchers;
                context._activeStreamingDocument = savedDocDocument;
                context.PopContextItem();
            }

            await context.DrainStreamingOutputAsync(options.CancellationToken).ConfigureAwait(false);

            if (isStreamingJsonOutput)
                await FinalizeJsonOutputAsync(context, outputBuilder, outputSink, streamingPrincipalOutput, nodeStore, options).ConfigureAwait(false);

            SecondaryResultDocuments = context.SecondaryResults;

            if (outputSink != null)
            {
                if (finalizer != null)
                {
                    await finalizer.CompleteAsync(options.CancellationToken).ConfigureAwait(false);
                    ResultMarkup = finalizer.Markup?.ToString();
                }
                return;
            }

            var docOutput = outputBuilder.ToString();
            var docOutDecl = context.PrimaryOutputMatchedDeclaration ?? _stylesheet.PrincipalOutput;
            if (options.KeepResultMarkup)
                ResultMarkup = docOutput;
            docOutput = FinalizeOutput(docOutput, docOutDecl, context.PrincipalOutputCharacterMaps, FinalizeKind.StreamingBuffered, context.AllowedOutputMethods);
            outputBuilder.Clear();
            outputBuilder.Append(docOutput);
            return;
        }

        var processor = new StreamingXmlProcessor(
            _stylesheet, _templateIndex, context, nodeStore, EffectiveInitialMode(options.InitialMode),
            streamingAccumulators)
        {
            DocumentUri = options.SourceDocumentUri?.AbsoluteUri,
        };
        // The document node of the pass, so the accumulator rules that match it are evaluated at
        // its start and end, as the pass for a rule for the document node does: with no such rule
        // an accumulator-rule match="/" never ran, and every node read the initial value.
        // The context is this transformation's own, so it is not restored when the pass fails.
        var savedDocument = context._activeStreamingDocument;
        context._activeStreamingDocument = syntheticDoc;
        await processor.ProcessAsync(inputReader, options.CancellationToken)
            .ConfigureAwait(false);
        context._activeStreamingDocument = savedDocument;

        // Final drain — anything emitted after the last event-boundary drain.
        await context.DrainStreamingOutputAsync(options.CancellationToken).ConfigureAwait(false);

        if (isStreamingJsonOutput)
            await FinalizeJsonOutputAsync(context, outputBuilder, outputSink, streamingPrincipalOutput, nodeStore, options).ConfigureAwait(false);

        // Surface secondary results to the engine regardless of sink mode.
        SecondaryResultDocuments = context.SecondaryResults;

        // Sink path (FinalizeKind.StreamingSink): the result was written to the sink as it was
        // produced, through the finalizer's serialization steps; what they still hold is written
        // now. Secondary results were surfaced above, so the builder stays empty.
        if (outputSink != null)
        {
            if (finalizer != null)
            {
                await finalizer.CompleteAsync(options.CancellationToken).ConfigureAwait(false);
                ResultMarkup = finalizer.Markup?.ToString();
            }
            return;
        }

        var output = outputBuilder.ToString();

        // Route buffered streaming output through the same full finalization the non-streaming
        // delivery paths use (TransformAsync, node-source, initial-context-item). Previously this
        // path applied a bespoke subset (indentation / xml-decl / doctype / BOM / escape-uri) and
        // omitted text-strip, html method handling, content-type, character maps, and
        // normalization \u2014 that divergence was the bug. FinalizeOutput only runs the indentation
        // step for XML/HTML/XHTML methods, so JSON already serialized via FinalizeJsonOutput above
        // is not re-indented or corrupted.
        var streamOutputDecl = context.PrimaryOutputMatchedDeclaration ?? _stylesheet.PrincipalOutput;
        if (options.KeepResultMarkup)
            ResultMarkup = output;
        output = FinalizeOutput(output, streamOutputDecl, context.PrincipalOutputCharacterMaps, FinalizeKind.StreamingBuffered, context.AllowedOutputMethods);

        // Replace the builder's contents with the post-processed output so the calling
        // wrapper sees the same string the original method returned.
        outputBuilder.Clear();
        outputBuilder.Append(output);
    }

    /// <summary>
    /// Recursively checks whether a sequence constructor contains an
    /// <c>xsl:apply-templates</c> instruction. Used by the streaming document-node
    /// template dispatch to decide whether the body drives the forward pass itself
    /// (apply-templates) or whether the processor must run in subscription-dispatch-only
    /// mode. Mirrors the local <c>ContentContainsApplyTemplates</c> helper used by the
    /// xsl:source-document streamable path.
    /// </summary>
    /// <summary>
    /// The rule for the document node that a streamable transform would dispatch through, or
    /// null. Where its body cannot be driven off the live reader at the document level (see
    /// <see cref="DocLevelWholeInputBuffer"/>), it must run against a fully materialized input,
    /// so the caller routes to the in-memory engine instead of the streaming pass.
    /// </summary>
    private XsltTemplate? DocNodeTemplate(XsltTransformOptions? options)
    {
        // Named-initial-template invocations don't dispatch through match="/".
        if (options?.InitialTemplate != null) return null;

        var probeStore = new XdmInMemoryStore();
        var probeDoc = new XdmDocument
        {
            StringValueResolver = probeStore.StringValueResolver,
            Id = probeStore.NextId(),
            Document = new DocumentId(0),
            Children = []
        };
        probeStore.Register(probeDoc);

        XsltTemplate? docNodeTemplate;
        var ctx = new DefaultXsltExecutionContext(
            _stylesheet, _templateIndex, probeDoc, new StringBuilder(),
            options ?? new XsltTransformOptions(), probeStore);
        ctx.Owner = this;
        using (var mc = ctx.AcquireMatchContext())
            docNodeTemplate = _templateIndex.FindMatchingTemplate(probeDoc, EffectiveInitialMode(options?.InitialMode), mc.Value);

        return docNodeTemplate;
    }

    /// <summary>
    /// #143 Phase 1.5 — the document-level whole-input-buffer decision, unified across the two
    /// document-level sites (<see cref="DocNodeTemplateReadWholeCause"/> and the
    /// xsl:source-document streamable path). ADDITIVE: it buffers when EITHER the proven legacy
    /// executor-capability detector <see cref="StreamingSubtreeBufferDetector.RequiresWholeInputBuffer"/>
    /// demands it, OR the posture/sweep classifier's <see cref="StreamingPlanner.Plan"/> derives
    /// <see cref="StreamingPlan.BufferWholeInput"/>. Because it only ever ORs in more buffering, a
    /// body the classifier declares guaranteed-streamable (<see cref="StreamingPlan.StreamInline"/>)
    /// never triggers it. This closes the doc-level cases the legacy detector alone misses.
    /// <para>
    /// (#143 Phase 1.5) The former <c>xsl:iterate</c> carve-out is RETIRED: the classifier now
    /// models the map:/array:/math: function libraries and fn:random-number-generator as grounded
    /// (namespace-aware), map/array lookups and grounded-target dynamic calls, and no longer lets an
    /// in-body xsl:variable binding's posture widen the body result posture. si-iterate-037's
    /// map-accumulating iterate body therefore classifies guaranteed-streamable
    /// (<see cref="StreamingPlan.StreamInline"/>) — it is never buffered, so no 100K-iteration hang.
    /// </para>
    /// </summary>
    internal static bool DocLevelWholeInputBuffer(Ast.XsltSequenceConstructor? body, XsltStylesheet stylesheet)
    {
        // accumulator-after() of the document node and nothing else read: the pass runs first,
        // then the body (xslt#461). The dispatches make the same test.
        if (body is not null && StreamedBodyShape.IsAnsweredAfterThePass(body, stylesheet))
            return false;
        if (StreamingSubtreeBufferDetector.RequiresWholeInputBuffer(body))
            return true;
        if (body is null)
            return false;
        // More than one instruction reads downward from the document node, and the reader goes
        // past once: the second xsl:apply-templates of two found nothing left, with no error
        // (xslt#298).
        if (StreamabilityChecker.HasSeveralConsumingOperands(body))
            return true;
        if (StreamingPlanner.Plan(body, new StreamingContext(Posture.Striding, InStreamedScope: true,
                FoldsComputedAggregates: true))
            == StreamingPlan.BufferWholeInput)
            return true;
        // The live reader is for the shapes it is proven on. A read of the input that nothing
        // carries out is made on a document node with no children (xslt#343).
        return !StreamedBodyShape.IsProvenForDocument(body, stylesheet);
    }

    private static bool ContentContainsApplyTemplatesStreaming(Ast.XsltSequenceConstructor? body)
    {
        if (body == null) return false;
        foreach (var insn in body.Instructions)
        {
            switch (insn)
            {
                case Ast.XsltApplyTemplates:
                    return true;
                // apply-templates is commonly wrapped in literal result elements
                // (e.g. <html>…<section><xsl:apply-templates/></section></html>) —
                // descend into every container so the doc-node dispatch correctly
                // recognizes the body as driving the stream via apply-templates
                // (and does NOT run in subscription-dispatch-only mode, which would
                // leave child elements unmatched). xsl:result-document is one such
                // container: a match="/" body of <xsl:result-document><xsl:apply-templates/>
                // </xsl:result-document> must keep the active streaming processor live
                // so the inner apply-templates streams into the redirected secondary
                // output rather than running against the empty synthetic document.
                case Ast.XsltLiteralResultElement lre when ContentContainsApplyTemplatesStreaming(lre.Content):
                case Ast.XsltCopy cp when ContentContainsApplyTemplatesStreaming(cp.Content):
                case Ast.XsltForEach fe when ContentContainsApplyTemplatesStreaming(fe.Body):
                case Ast.XsltResultDocument rd when ContentContainsApplyTemplatesStreaming(rd.Content):
                case Ast.XsltSequenceConstructor nested when ContentContainsApplyTemplatesStreaming(nested):
                // A local variable, xsl:element and xsl:where-populated contain a sequence
                // constructor too. A match="/" body of <xsl:variable><xsl:apply-templates/>
                // </xsl:variable> was not recognised as driving the stream, so it ran against the
                // empty synthetic document: the variable held nothing, whatever the templates
                // returned (si-fork-812, where the matched template builds maps).
                case Ast.XsltVariableInstruction v when v.Content != null && ContentContainsApplyTemplatesStreaming(v.Content):
                case Ast.XsltElement el when ContentContainsApplyTemplatesStreaming(el.Content):
                case Ast.XsltWherePopulated wp when ContentContainsApplyTemplatesStreaming(wp.Content):
                    return true;
                case Ast.XsltFork fk when fk.Sequences.Exists(ContentContainsApplyTemplatesStreaming):
                    return true;
                case Ast.XsltIf i when ContentContainsApplyTemplatesStreaming(i.Then):
                    return true;
                case Ast.XsltChoose c:
                    foreach (var w in c.When)
                        if (ContentContainsApplyTemplatesStreaming(w.Body)) return true;
                    if (ContentContainsApplyTemplatesStreaming(c.Otherwise)) return true;
                    break;
                // xsl:try is transparent to the streaming crawl: a body-form
                // <xsl:try><xsl:apply-templates/><xsl:catch/></xsl:try> at match="/"
                // drives the stream through the wrapped apply-templates exactly as a
                // bare apply-templates would (the catch only supplies a grounded fallback
                // on error). Descend into the try body and each catch body so the
                // doc-node dispatch keeps the active streaming processor live rather than
                // running in subscription-dispatch-only mode — which would leave the
                // wrapped apply-templates evaluating against the empty synthetic document
                // and emit nothing (si-try-200).
                case Ast.XsltTry tr:
                    if (tr.Body != null && ContentContainsApplyTemplatesStreaming(tr.Body)) return true;
                    foreach (var cat in tr.Catches)
                        if (cat.Body != null && ContentContainsApplyTemplatesStreaming(cat.Body)) return true;
                    break;
            }
        }
        return false;
    }

    /// <summary>
    /// Navigates from a document root to the node specified by a simple XPath expression.
    /// Supports expressions like "/doc", "/doc/child", "/*".
    /// </summary>
    private static XdmNode? NavigateSourceSelect(XdmDocument doc, string select, XdmInMemoryStore store)
    {
        var trimmed = select.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "/")
            return doc;

        // Parse simple path: /name1/name2/...
        if (!trimmed.StartsWith('/'))
            return null;

        XdmNode current = doc;
        var segments = trimmed[1..].Split('/');
        foreach (var segment in segments)
        {
            if (string.IsNullOrEmpty(segment))
                continue;

            // Find matching child node
            XdmNode? found = null;
            var children = current switch
            {
                XdmDocument docNode => docNode.Children,
                XdmElement elemNode => elemNode.Children,
                _ => []
            };

            if (segment == "text()")
            {
                // Select first text child
                foreach (var childId in children)
                {
                    var child = store.GetNode(childId);
                    if (child is XdmText)
                    {
                        found = child;
                        break;
                    }
                }
            }
            else
            {
                // Select first matching element child
                foreach (var childId in children)
                {
                    var child = store.GetNode(childId);
                    if (child is XdmElement elem && (segment == "*" || elem.LocalName == segment))
                    {
                        found = child;
                        break;
                    }
                }
            }

            if (found == null)
                return null;
            current = found;
        }

        return current;
    }

    /// <summary>
    /// The source document validated against the schemas in scope, as a tree whose nodes have
    /// the type annotations of the schema; null when
    /// <see cref="XsltTransformOptions.SourceValidation"/> does not ask for validation.
    /// </summary>
    private XdmDocument? ValidatedSource(XmlDocument doc, XdmInMemoryStore store, XsltTransformOptions? options)
    {
        if (options?.SourceValidation is not (Ast.ValidationMode.Strict or Ast.ValidationMode.Lax) || doc.DocumentElement is null)
            return null;
        return ValidateDocument(doc, store, _schemaProvider, _stylesheet,
            options.SourceValidation == Ast.ValidationMode.Strict, options.SourceDocumentUri?.ToString());
    }

    /// <summary>
    /// <paramref name="doc"/> validated against the schemas of <paramref name="schemaProvider"/>,
    /// as a tree whose nodes have the type annotations of the schema; null when the stylesheet
    /// strips input type annotations (the document is validated, and then read untyped). A
    /// document that is not valid is XTTE1510 (strict) or XTTE1515 (lax). For the principal
    /// source (<see cref="XsltTransformOptions.SourceValidation"/>) and for the documents
    /// fn:doc and its kin read (<see cref="XsltTransformOptions.DocumentValidation"/>).
    /// </summary>
    internal static XdmDocument? ValidateDocument(XmlDocument doc, XdmInMemoryStore store,
        PhoenixmlDb.XQuery.ISchemaProvider? schemaProvider, Ast.XsltStylesheet stylesheet, bool strict, string? documentUri)
    {
        if (doc.DocumentElement is not { } root)
            return null;
        var provider = schemaProvider
            ?? throw new XsltException("XTTE1545: Validation of the source document requires a schema provider on the XsltTransformer");
        // input-type-annotations="strip" in any module (XSLT 3.0 §4.3): the source is validated,
        // and its type annotations are taken away, as by validation="strip". It was ignored.
        var stripAnnotations = StripsInputTypeAnnotations(stylesheet);
        // Strict: the outermost element must have a declaration. System.Xml only warns of an
        // element in a namespace it has no schema for.
        if (strict && !provider.HasElementDeclaration(root.NamespaceURI, root.LocalName))
            throw new XsltException(
                $"XTTE1510: The source document is not valid: the schemas in scope have no declaration of its outermost element '{{{root.NamespaceURI}}}{root.LocalName}'");
        // The document as it was read, with its entities expanded and without its document
        // type declaration, which the validating parse has no use for and does not accept.
        var text = new StringBuilder();
        foreach (XmlNode child in doc.ChildNodes)
        {
            if (child.NodeType is not (XmlNodeType.DocumentType or XmlNodeType.XmlDeclaration))
                text.Append(child.OuterXml);
        }
        var sourceText = text.ToString();
        // The entities its document type declaration declares: a value of type xs:ENTITY names
        // one of them, and the validating parse does not read the declaration (W3C as-3301).
        var declared = new List<string>();
        if (doc.DocumentType?.Entities is { } entities)
        {
            foreach (XmlNode entity in entities)
                declared.Add(entity.Name);
        }
        using var entityScope = declared.Count > 0 ? PhoenixmlDb.XQuery.XsdSchemaProvider.DeclaringEntities(declared) : null;
        try
        {
            var mode = strict ? PhoenixmlDb.XQuery.ValidationMode.Strict : PhoenixmlDb.XQuery.ValidationMode.Lax;
            // With the URI of the source where the provider can take one, for base-uri().
            if (stripAnnotations)
            {
                provider.ValidateXml(sourceText, mode);
                return null;
            }
            var validated = provider is PhoenixmlDb.XQuery.XsdSchemaProvider xsd
                ? xsd.ValidateAndAnnotate(sourceText, store, mode, null, null, documentUri)
                : provider.ValidateAndAnnotate(sourceText, store, mode, null, null);
            return validated as XdmDocument;
        }
        catch (PhoenixmlDb.XQuery.SchemaValidationException ex)
        {
            throw new XsltException($"{(strict ? "XTTE1510" : "XTTE1515")}: The source document is not valid: {ex.Message}");
        }
    }

    /// <summary>Whether a module of the stylesheet has input-type-annotations="strip".</summary>
    internal static bool StripsInputTypeAnnotations(Ast.XsltStylesheet stylesheet)
    {
        if (stylesheet.InputTypeAnnotations == Ast.TypeAnnotations.Strip)
            return true;
        foreach (var module in stylesheet.Includes)
            if (StripsInputTypeAnnotations(module))
                return true;
        foreach (var module in stylesheet.Imports)
            if (StripsInputTypeAnnotations(module))
                return true;
        return false;
    }

    internal static XdmDocument ConvertToXdm(XmlDocument doc, XdmInMemoryStore store, string? documentUri = null)
    {
        var docId = store.NextId();
        var docElementId = NodeId.None;

        var children = new List<NodeId>();
        foreach (XmlNode child in doc.ChildNodes)
        {
            // Skip text nodes (including whitespace) at the document level.
            // While the XDM spec allows text children of document nodes, in practice
            // XML parsers may add whitespace artifacts. Exclude them from children but
            // still include in string value (computed from doc.InnerText).
            if (child.NodeType is XmlNodeType.Text or XmlNodeType.Whitespace
                or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA)
                continue;

            var effectiveDocUri = documentUri ?? doc.BaseURI;
            var childNode = ConvertXmlNode(child, store, docId, new DocumentId(1), effectiveDocUri);
            if (childNode != null)
            {
                children.Add(childNode.Id);
                if (childNode is XdmElement && docElementId == NodeId.None)
                    docElementId = childNode.Id;
            }
        }

        var docNode = new XdmDocument
        {
            StringValueResolver = store.StringValueResolver,
            Id = docId,
            Document = new DocumentId(1),
            Parent = NodeId.None,
            DocumentElement = docElementId,
            DocumentUri = documentUri ?? doc.BaseURI,
            Children = children,
            DocumentElementLocalName = doc.DocumentElement?.LocalName
        };
        // Compute string value (concatenation of all descendant text nodes).
        // Use DocumentElement.InnerText to exclude document-level whitespace text nodes
        // that aren't modeled as XDM children (we skip text at document level above).
        docNode._stringValue = doc.DocumentElement?.InnerText ?? "";

        store.Register(docNode);
        return docNode;
    }

    /// <summary>
    /// Builds a document node around one node already parsed as part of a wrapper. This avoids
    /// serializing the node to <see cref="XmlNode.OuterXml"/> and parsing it into a second DOM.
    /// </summary>
    internal static XdmDocument ConvertNodeToXdm(XmlNode root, XdmInMemoryStore store, string? documentUri = null)
    {
        var docId = store.NextId();
        var children = new List<NodeId>(1);
        var docElementId = NodeId.None;
        var effectiveDocUri = documentUri ?? root.BaseURI;
        if (root.NodeType is not (XmlNodeType.Text or XmlNodeType.Whitespace
            or XmlNodeType.SignificantWhitespace or XmlNodeType.CDATA))
        {
            var child = ConvertXmlNode(root, store, docId, new DocumentId(1), effectiveDocUri);
            if (child != null)
            {
                children.Add(child.Id);
                if (child is XdmElement)
                    docElementId = child.Id;
            }
        }

        var document = new XdmDocument
        {
            StringValueResolver = store.StringValueResolver,
            Id = docId,
            Document = new DocumentId(1),
            Parent = NodeId.None,
            DocumentElement = docElementId,
            DocumentUri = documentUri ?? root.BaseURI,
            Children = children,
            DocumentElementLocalName = root is XmlElement element ? element.LocalName : null,
            _stringValue = root.NodeType == XmlNodeType.Element ? root.InnerText : "",
        };
        store.Register(document);
        return document;
    }

    /// <summary>
    /// What an element of an <see cref="XmlDocument"/> gives its children in <see cref="ConvertXmlNode"/>:
    /// its in-scope namespaces in the order of <c>GetNamespacesInScope(XmlNamespaceScope.All)</c>, less
    /// <c>xml</c>, and its <see cref="XmlNode.BaseURI"/>. System.Xml computes both by walking the
    /// ancestors, and the element's <see cref="XmlNode.InnerText"/> by walking its descendants, so a
    /// tree of depth N took time about N squared to build (#639). A child's are computed from its
    /// parent's: its own declarations (<c>GetNamespacesInScope(Local)</c>) first, then the parent's
    /// bindings of the other prefixes; the parent's base URI (System.Xml returns it for an element or
    /// a processing instruction whose parent is an element); and the string value from the children's.
    /// </summary>
    private sealed record ParentFacts(XmlElement Element, IReadOnlyList<KeyValuePair<string, string>> InScope, string BaseUri);

    private static IReadOnlyList<KeyValuePair<string, string>> InScopeNamespaces(XmlElement element, ParentFacts? parent)
    {
        if (parent is null)
        {
            var all = new List<KeyValuePair<string, string>>();
            foreach (var kvp in element.CreateNavigator()!.GetNamespacesInScope(System.Xml.XmlNamespaceScope.All))
                if (kvp.Key != "xml")
                    all.Add(kvp);
            return all;
        }
        if (!element.HasAttributes)
            return parent.InScope;
        var local = element.CreateNavigator()!.GetNamespacesInScope(System.Xml.XmlNamespaceScope.Local);
        if (local.Count == 0)
            return parent.InScope;
        var result = new List<KeyValuePair<string, string>>(local.Count + parent.InScope.Count);
        foreach (var kvp in local)
            if (kvp.Key != "xml" && !(kvp.Key.Length == 0 && kvp.Value.Length == 0)) // xmlns="" is not a binding
                result.Add(kvp);
        foreach (var kvp in parent.InScope)
            if (!local.ContainsKey(kvp.Key))
                result.Add(kvp);
        return result;
    }

    private static XdmNode? ConvertXmlNode(XmlNode xmlNode, XdmInMemoryStore store, NodeId parentId, DocumentId docId, string? documentBaseUri = null, ParentFacts? parent = null)
    {
        // The parent's facts hold only for a node whose parent is that element.
        if (parent is not null && !ReferenceEquals(xmlNode.ParentNode, parent.Element))
            parent = null;

        // One frame per element of the source, before any template runs: a stack overflow here
        // cannot be caught, and it takes the process with it.
        if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack())
            throw new XsltException("XTDE0000: The source document is nested too deeply to load on this thread's stack.");

        switch (xmlNode.NodeType)
        {
            case XmlNodeType.Element:
            {
                var elemId = store.NextId();
                var elemNsId = store.InternNamespace(xmlNode.NamespaceURI ?? "");

                // RECOVER (temp-tree base-URI preservation): capture and drop the sentinel
                // namespace declaration + attribute, stamping CopySourceBaseUri below.
                string? recoveredBaseUri = null;

                var baseUri = parent?.BaseUri ?? xmlNode.BaseURI;
                ParentFacts? facts = null;

                // Collect all in-scope namespace declarations (including inherited ones)
                var nsDecls = new List<NamespaceBinding>();
                var seenPrefixes = new HashSet<string>();
                if (xmlNode is XmlElement xmlElem)
                {
                    var inScope = InScopeNamespaces(xmlElem, parent);
                    facts = new ParentFacts(xmlElem, inScope, baseUri);
                    foreach (var kvp in inScope)
                    {
                        if (string.Equals(kvp.Value, BaseSentinelNs, StringComparison.Ordinal))
                            continue; // drop the sentinel namespace declaration
                        nsDecls.Add(new NamespaceBinding(kvp.Key, store.InternNamespace(kvp.Value)));
                        seenPrefixes.Add(kvp.Key);
                    }

                    // GetNamespacesInScope reports BINDINGS, and an undeclared default namespace
                    // is the absence of one — so xmlns="" is simply omitted and left no trace in
                    // the node model. Every consumer that walks ancestors looking for the
                    // nearest default then found the one this element had explicitly undeclared:
                    //
                    //   <outer xmlns="urn:o"><undeclared xmlns=""/></outer>
                    //   in-scope-prefixes($undeclared)  ->  ("xml", "")   should be ("xml")
                    //   $undeclared/namespace::*        ->  [=urn:o]      should be xml only
                    //
                    // namespace-uri() was right the whole time (it reads the element's own
                    // NamespaceURI), so the model disagreed with itself and only the
                    // namespace-set consumers were wrong.
                    //
                    // Recording it explicitly gives GatherInScopeNamespaces the ("", None) entry
                    // it already knows how to honour — it marks "" undeclared and stops
                    // inheriting. Keyed off the literal attribute, so documents that never
                    // undeclare anything are untouched.
                    if (!seenPrefixes.Contains("") && xmlElem.HasAttribute("xmlns")
                        && xmlElem.GetAttribute("xmlns").Length == 0)
                    {
                        nsDecls.Add(new NamespaceBinding("", NamespaceId.None));
                        seenPrefixes.Add("");
                    }
                }
                else if (xmlNode.Attributes != null)
                {
                    foreach (XmlAttribute attr in xmlNode.Attributes)
                    {
                        if (attr.Name == "xmlns")
                        {
                            nsDecls.Add(new NamespaceBinding("", store.InternNamespace(attr.Value)));
                        }
                        else if (attr.Name.StartsWith("xmlns:", StringComparison.Ordinal))
                        {
                            if (string.Equals(attr.Value, BaseSentinelNs, StringComparison.Ordinal))
                                continue; // drop the sentinel namespace declaration
                            var prefix = attr.Name[6..];
                            nsDecls.Add(new NamespaceBinding(prefix, store.InternNamespace(attr.Value)));
                        }
                    }
                }

                // Convert attributes
                var attrIds = new List<NodeId>();
                if (xmlNode.Attributes != null)
                {
                    foreach (XmlAttribute attr in xmlNode.Attributes)
                    {
                        // Skip xmlns declarations
                        if (attr.Name == "xmlns" || attr.Name.StartsWith("xmlns:", StringComparison.Ordinal))
                            continue;
                        // Capture + drop the sentinel attribute (never a real XDM attribute)
                        if (string.Equals(attr.NamespaceURI, BaseSentinelNs, StringComparison.Ordinal)
                            && attr.LocalName == BaseSentinelLocalName)
                        {
                            recoveredBaseUri = attr.Value;
                            continue;
                        }

                        var attrId = store.NextId();
                        // The DTD's attribute-list declarations type an attribute also when the DTD
                        // does not declare its element; GetElementById sees only declared elements.
                        var declared = DtdAttributeDeclarations.KindOf(attr);
                        var isId = (attr.LocalName == "id" && attr.Prefix == "xml")
                            || declared == DtdAttributeDeclarations.Kind.Id
                            || attr.SchemaInfo?.SchemaType?.TypeCode == System.Xml.Schema.XmlTypeCode.Id
                            || (attr.OwnerDocument?.GetElementById(attr.Value) == attr.OwnerElement
                                && attr.OwnerElement != null);
                        var xdmAttr = new XdmAttribute
                        {
                            Id = attrId,
                            Document = docId,
                            Parent = elemId,
                            Namespace = store.InternNamespace(attr.NamespaceURI ?? ""),
                            LocalName = attr.LocalName,
                            Prefix = string.IsNullOrEmpty(attr.Prefix) ? null : attr.Prefix,
                            Value = attr.Value,
                            IsId = isId,
                            IsIdRef = declared == DtdAttributeDeclarations.Kind.IdRef
                        };
                        store.Register(xdmAttr);
                        attrIds.Add(attrId);
                    }
                }

                // Convert children, and compute the string value (the concatenation of all descendant
                // text, as XmlNode.InnerText gives it) from theirs.
                var childIds = new List<NodeId>();
                var stringValue = "";
                StringBuilder? stringValueBuilder = null;
                foreach (XmlNode child in xmlNode.ChildNodes)
                {
                    var childNode = ConvertXmlNode(child, store, elemId, docId, documentBaseUri, facts);
                    if (childNode != null)
                        childIds.Add(childNode.Id);
                    var part = child.FirstChild is null
                        ? child.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.Whitespace or XmlNodeType.SignificantWhitespace
                            ? child.Value ?? ""
                            : ""
                        : child is XmlElement && childNode is XdmElement { _stringValue: { } known }
                            ? known
                            : child.InnerText;
                    if (part.Length == 0)
                        continue;
                    if (stringValue.Length == 0 && stringValueBuilder is null)
                        stringValue = part;
                    else
                        (stringValueBuilder ??= new StringBuilder(stringValue)).Append(part);
                }
                if (stringValueBuilder is not null)
                    stringValue = stringValueBuilder.ToString();

                // Capture entity-derived base URI when it differs from the document's base URI
                string? entityBaseUri = null;
                if (!string.IsNullOrEmpty(baseUri) && documentBaseUri != null
                    && !string.Equals(baseUri, documentBaseUri, StringComparison.Ordinal))
                {
                    entityBaseUri = baseUri;
                }

                var elem = new XdmElement
                {
                    StringValueResolver = store.StringValueResolver,
                    Id = elemId,
                    Document = docId,
                    Parent = parentId,
                    Namespace = elemNsId,
                    LocalName = xmlNode.LocalName,
                    Prefix = string.IsNullOrEmpty(xmlNode.Prefix) ? null : xmlNode.Prefix,
                    BaseUri = entityBaseUri,
                    CopySourceBaseUri = recoveredBaseUri,
                    Attributes = attrIds,
                    Children = childIds,
                    NamespaceDeclarations = nsDecls.Count > 0
                        ? nsDecls.ToArray()
                        : XdmElement.EmptyNamespaceDeclarations
                };
                elem._stringValue = stringValue;
                store.Register(elem);
                return elem;
            }

            case XmlNodeType.Text:
            case XmlNodeType.CDATA:
            case XmlNodeType.Whitespace:
            case XmlNodeType.SignificantWhitespace:
            {
                var textId = store.NextId();
                var text = new XdmText
                {
                    Id = textId,
                    Document = docId,
                    Parent = parentId,
                    Value = xmlNode.Value ?? ""
                };
                store.Register(text);
                return text;
            }

            case XmlNodeType.Comment:
            {
                var commentId = store.NextId();
                var comment = new XdmComment
                {
                    Id = commentId,
                    Document = docId,
                    Parent = parentId,
                    Value = xmlNode.Value ?? ""
                };
                store.Register(comment);
                return comment;
            }

            case XmlNodeType.ProcessingInstruction:
            {
                var piId = store.NextId();
                // Capture entity-derived base URI for PIs
                string? piBaseUri = null;
                var baseUri = parent?.BaseUri ?? xmlNode.BaseURI;
                if (!string.IsNullOrEmpty(baseUri) && documentBaseUri != null
                    && !string.Equals(baseUri, documentBaseUri, StringComparison.Ordinal))
                {
                    piBaseUri = baseUri;
                }
                var pi = new XdmProcessingInstruction
                {
                    Id = piId,
                    Document = docId,
                    Parent = parentId,
                    Target = xmlNode.Name,
                    Value = xmlNode.Value ?? "",
                    BaseUri = piBaseUri
                };
                store.Register(pi);
                return pi;
            }

            default:
                return null;
        }
    }

    /// <summary>
    /// Strips whitespace-only text nodes from elements matching xsl:strip-space declarations.
    /// A whitespace text node is removed if its parent element matches strip-space and the
    /// matching strip declaration is at least as SPECIFIC as any matching preserve declaration
    /// (XSLT 3.0 §4.4: QName 0, prefix:* -0.25, * -0.5). So an explicit
    /// <c>strip-space elements="db:article"</c> beats a blanket <c>preserve-space elements="*"</c>,
    /// and a tie goes to stripping — see the <c>&gt;=</c> below.
    /// <para>
    /// The comment this replaces said preserve simply takes priority when both match, which is not
    /// what the code does and would have the blanket preserve win.
    /// </para>
    /// <para>
    /// LIMITATION: only specificity is considered. §4.4 resolves import precedence FIRST, but
    /// <c>NameTest</c> (declared in the sibling XQuery project) carries no precedence field, so two
    /// equally-specific declarations at different import levels cannot be distinguished here.
    /// </para>
    /// </summary>
    internal static void StripWhitespaceNodes(XdmDocument doc, List<WhitespaceDeclaration> stripSpace, List<WhitespaceDeclaration> preserveSpace, XdmInMemoryStore store)
    {
        StripWhitespaceRecursive(doc, stripSpace, preserveSpace, store, underXmlSpacePreserve: false);

        // Recompute document string value once after all stripping is complete
        var sb = new StringBuilder();
        foreach (var childId in doc.Children)
        {
            var child = store.GetNode(childId);
            if (child is XdmText t)
                sb.Append(t.Value);
            else if (child is XdmElement e)
                sb.Append(e.StringValue);
        }
        doc._stringValue = sb.ToString();
    }

    private static void StripWhitespaceRecursive(XdmNode parent, List<WhitespaceDeclaration> stripSpace, List<WhitespaceDeclaration> preserveSpace, XdmInMemoryStore store, bool underXmlSpacePreserve)
    {
        // xml:space is inherited: the nearest ancestor-or-self carrying it decides (XSLT 3.0 §4.3 —
        // whitespace under xml:space="preserve" is not stripped, whatever xsl:strip-space says;
        // xml:space="default" switches stripping back on below it). This path ignored xml:space
        // entirely and stripped such whitespace anyway. The streaming path, which gets whitespace
        // from an XmlReader that reports it as SignificantWhitespace there, kept it — the two
        // disagreed, and the streamed one was right.
        if (parent is XdmElement spaced)
        {
            foreach (var attr in store.GetAttributes(spaced))
            {
                if (attr.Namespace == NamespaceId.Xml && attr.LocalName == "space")
                {
                    underXmlSpacePreserve = attr.Value == "preserve";
                    break;
                }
            }
        }

        var children = parent switch
        {
            XdmDocument d => d.Children,
            XdmElement e => e.Children,
            _ => null
        };
        if (children == null || children.Count == 0)
            return;

        // Recurse into child elements FIRST (bottom-up processing ensures
        // children have correct string values before parent recomputation)
        foreach (var childId in children)
        {
            var childNode = store.GetNode(childId);
            if (childNode is XdmElement or XdmDocument)
            {
                StripWhitespaceRecursive(childNode, stripSpace, preserveSpace, store, underXmlSpacePreserve);
            }
        }

        // If this is an element, check whether to strip whitespace text children
        if (parent is XdmElement elem)
        {
            // Find the best-matching strip and preserve declarations. XSLT 1.0 §3.4, carried into
            // 3.0 §4.4, resolves this in two ORDERED steps:
            //
            //   "First, any match with lower import precedence than another match is ignored.
            //    Next, any match with a NameTest that has a lower default priority than the
            //    default priority of the NameTest of another match is ignored."
            //
            // Import precedence DOMINATES default priority. Comparing priority alone — which is
            // what this did before #139 — inverts every cross-module case: a blanket
            // preserve-space elements="*" in the principal module must beat an explicit
            // strip-space elements="db:para" reached through xsl:import, despite being far less
            // specific. Default priorities are QName=0, prefix:*=-0.25, *=-0.5.
            var shouldStrip = !underXmlSpacePreserve && ShouldStripWhitespaceIn(elem, stripSpace, preserveSpace);

            if (shouldStrip && children is List<NodeId> childList)
            {
                var countBefore = childList.Count;
                childList.RemoveAll(id =>
                {
                    var node = store.GetNode(id);
                    return node is XdmText text && string.IsNullOrWhiteSpace(text.Value);
                });
                // Recompute only this element's string value (children already have
                // correct values from bottom-up processing above)
                if (childList.Count != countBefore)
                    RecomputeStringValueLocal(elem, store);
            }
        }
    }

    /// <summary>
    /// Whether whitespace-only text children of <paramref name="elem"/> are stripped by the
    /// stylesheet's xsl:strip-space / xsl:preserve-space declarations. Shared by the tree path and
    /// the streaming has-children() lookahead, so the two cannot disagree about what a child is.
    /// </summary>
    internal static bool ShouldStripWhitespaceIn(
        XdmElement elem, List<WhitespaceDeclaration> stripSpace, List<WhitespaceDeclaration> preserveSpace)
        => ShouldStripWhitespaceIn(XdmInMemoryStore.CanonicalNamespaceId(elem, elem.Namespace), elem.LocalName, stripSpace, preserveSpace);

    /// <summary>Name-keyed form, for the streaming reader, which has a name but no element node.</summary>
    internal static bool ShouldStripWhitespaceIn(
        NamespaceId ns, string localName, List<WhitespaceDeclaration> stripSpace, List<WhitespaceDeclaration> preserveSpace)
    {
        var bestStrip = FindBestWhitespaceMatch(stripSpace, ns, localName);
        var bestPreserve = bestStrip is null ? null : FindBestWhitespaceMatch(preserveSpace, ns, localName);

        // Strip unless a preserve match outranks it. An exact tie (same precedence AND same
        // priority) still strips, preserving the previous behaviour; a same-precedence
        // same-name pair is rejected at parse time as XTSE0270 and never reaches here.
        return bestStrip is not null
            && (bestPreserve is null || !OutranksWhitespaceMatch(bestPreserve.Value, bestStrip.Value));
    }

    /// <summary>
    /// Recomputes only this element's cached _stringValue after strip-space.
    /// Does NOT walk ancestors — callers should handle ancestor recomputation separately.
    /// </summary>
    private static void RecomputeStringValueLocal(XdmElement elem, XdmInMemoryStore store)
    {
        var sb = new StringBuilder();
        CollectTextContent(elem, store, sb);
        elem._stringValue = sb.ToString();
    }

    /// <summary>
    /// Recomputes the cached _stringValue of an element after children have been modified
    /// (e.g., after strip-space removes whitespace-only text nodes).
    /// </summary>
    private static void RecomputeStringValue(XdmElement elem, XdmInMemoryStore store)
    {
        var sb = new StringBuilder();
        CollectTextContent(elem, store, sb);
        elem._stringValue = sb.ToString();

        // Also recompute ancestors up to the document root
        static void RecomputeAncestors(XdmNode node, XdmInMemoryStore s)
        {
            if (!node.Parent.HasValue || node.Parent.Value == NodeId.None)
                return;
            var parent = s.GetNode(node.Parent.Value);
            if (parent is XdmElement parentElem)
            {
                var parentSb = new StringBuilder();
                CollectTextContent(parentElem, s, parentSb);
                parentElem._stringValue = parentSb.ToString();
                RecomputeAncestors(parentElem, s);
            }
            else if (parent is XdmDocument parentDoc)
            {
                var docSb = new StringBuilder();
                foreach (var childId in parentDoc.Children)
                {
                    var child = s.GetNode(childId);
                    if (child is XdmText t)
                        docSb.Append(t.Value);
                    else if (child is XdmElement e)
                    { CollectTextContent(e, s, docSb); }
                }
                parentDoc._stringValue = docSb.ToString();
            }
        }
        RecomputeAncestors(elem, store);
    }

    private static void CollectTextContent(XdmElement elem, XdmInMemoryStore store, StringBuilder sb)
    {
        foreach (var childId in elem.Children)
        {
            var child = store.GetNode(childId);
            if (child is XdmText text)
                sb.Append(text.Value);
            else if (child is XdmElement childElem)
                CollectTextContent(childElem, store, sb);
        }
    }

    /// <summary>
    /// Computes default priority for a NameTest used in strip-space/preserve-space.
    /// QName = 0, prefix:* = -0.25, * = -0.5
    /// </summary>
    private static double NameTestDefaultPriority(NameTest test)
    {
        if (!test.IsLocalNameWildcard)
            return 0; // QName — specific element name
        if (!string.IsNullOrEmpty(test.NamespaceUri) && test.NamespaceUri != "*")
            return -0.25; // prefix:* — specific namespace, wildcard name
        return -0.5; // * — matches everything
    }

    /// <summary>
    /// The winning whitespace-control match for an element, or null when none matches:
    /// highest import precedence first (lowest <c>ImportPrecedence</c> number), then highest
    /// NameTest default priority.
    /// </summary>
    private static (int Precedence, double Priority)? FindBestWhitespaceMatch(
        List<WhitespaceDeclaration> declarations, NamespaceId ns, string localName)
    {
        (int Precedence, double Priority)? best = null;
        foreach (var decl in declarations)
        {
            if (!decl.Test.Matches(XdmNodeKind.Element, ns, localName))
                continue;
            var candidate = (decl.ImportPrecedence, NameTestDefaultPriority(decl.Test));
            if (best is null || OutranksWhitespaceMatch(candidate, best.Value))
                best = candidate;
        }
        return best;
    }

    /// <summary>
    /// True when <paramref name="a"/> beats <paramref name="b"/> under §4.4: higher import
    /// precedence (the LOWER number, per <see cref="WhitespaceDeclaration"/>) decides first, and
    /// only within one precedence level does the higher default priority decide.
    /// </summary>
    private static bool OutranksWhitespaceMatch(
        (int Precedence, double Priority) a, (int Precedence, double Priority) b) =>
        a.Precedence != b.Precedence ? a.Precedence < b.Precedence : a.Priority > b.Priority;

    /// <summary>
    /// Scoped capture of writes to a <see cref="StringBuilder"/> via a length cursor,
    /// not via a string copy of the existing content.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Replaces the historical pattern:
    /// </para>
    /// <code>
    /// var savedOutput = _output.ToString();   // O(N) alloc of whole buffer
    /// _output.Clear();
    /// ... write inner content ...
    /// var inner = _output.ToString();         // O(M) alloc of inner
    /// _output.Clear();
    /// _output.Append(savedOutput);            // O(N) copy back
    /// </code>
    /// <para>
    /// with the cursor-based equivalent that allocates only the inner string and
    /// truncates the builder back to its saved length on disposal:
    /// </para>
    /// <code>
    /// var saved = new XsltTransformEngine.ScopedOutputBuffer(_output);
    /// ... write inner content ...
    /// var inner = saved.GetWritten();         // O(M) alloc — the only one
    /// saved.Dispose();                        // O(1) truncate
    /// </code>
    /// <para>
    /// At <c>N = 100 MB</c> outer / <c>M = 1 KB</c> inner, the historical pattern
    /// allocates ~200 MB and copies the buffer twice; the cursor-based form
    /// allocates ~1 KB. This shows up most acutely in deeply-nested or
    /// many-iteration XSLT constructs over Dataverse-scale source documents.
    /// </para>
    /// <para>
    /// Used as a regular struct (not <c>using var</c> ref-struct) so it can be
    /// stored in a try/finally block for code that wants to do the truncate
    /// after a possibly-throwing body — many of the existing save/restore sites
    /// have that shape.
    /// </para>
    /// </remarks>
    internal struct ScopedOutputBuffer
    {
        private readonly OutputBuffer _buffer;
        private readonly int _savedLength;

        public ScopedOutputBuffer(OutputBuffer buffer)
        {
            _buffer = buffer;
            _savedLength = buffer.Length;
        }

        /// <summary>The length of <c>_output</c> at the time this scope was opened.</summary>
        public readonly int SavedLength => _savedLength;

        /// <summary>The number of characters written to <c>_output</c> since this scope was opened.</summary>
        /// <remarks>
        /// Clamped to be non-negative: the buffer can be shorter than <c>_savedLength</c> if it was
        /// <c>Clear()</c>ed underneath an open scope (e.g. an xsl:result-document or a finalize/flush
        /// path resets <c>_output</c>). In that case nothing this scope wrote survives, so the written
        /// length is 0 — without the clamp <c>GetWritten</c> would pass a negative count to
        /// <c>StringBuilder.ToString</c> and throw <c>ArgumentOutOfRangeException</c>.
        /// </remarks>
        public readonly int WrittenLength => System.Math.Max(0, _buffer.Length - _savedLength);

        /// <summary>Returns the slice of <c>_output</c> written since this scope was opened, as a new string.</summary>
        public readonly string GetWritten()
            => WrittenLength == 0 ? string.Empty : _buffer.ToString(_savedLength, WrittenLength);

        /// <summary>Truncates <c>_output</c> back to its saved length, discarding anything written in this scope.</summary>
        /// <remarks>
        /// Only shrinks — never grows. If the buffer was already cleared/truncated below
        /// <c>_savedLength</c> (see <see cref="WrittenLength"/>), setting <c>Length = _savedLength</c>
        /// would pad it back out with NUL characters; guarding avoids that corruption.
        /// </remarks>
        public readonly void Dispose()
        {
            if (_buffer.Length > _savedLength)
                _buffer.Length = _savedLength;
        }
    }

}
