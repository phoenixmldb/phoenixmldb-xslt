using System.IO;
using System.Xml;
using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Parser;
using PhoenixmlDb.Xslt.Ast;
using PhoenixmlDb.Xslt.Engine;

namespace PhoenixmlDb.Xslt;

/// <summary>
/// Strategy for choosing among multiple available versions of an XSLT 3.0 package that
/// all satisfy an <c>xsl:use-package/@package-version</c> range. The XSLT 3.0 REC leaves
/// the choice among matching versions implementation-defined; this enum selects the policy.
/// </summary>
public enum PackageVersionResolution
{
    /// <summary>Select the highest matching version (the spec-recommended default).</summary>
    Highest = 0,

    /// <summary>Select the lowest matching version.</summary>
    Lowest,

    /// <summary>
    /// No particular policy is required; any matching version is acceptable. Resolved
    /// deterministically as the highest matching version.
    /// </summary>
    Unspecified,
}

/// <summary>
/// Primary API for running XSLT transformations in .NET.
/// </summary>
/// <remarks>
/// <para>
/// <c>XsltTransformer</c> provides a simple three-step workflow for XSLT processing:
/// create an instance, load a stylesheet, and transform XML input. It supports
/// XSLT 3.0 and 4.0 features including streaming, packages, higher-order functions,
/// maps/arrays.
/// </para>
/// <para>
/// <b>Invocation styles:</b> XSLT defines three ways to start a transformation:
/// </para>
/// <list type="bullet">
/// <item><description>
/// <b>Apply templates</b> (default) — the processor matches templates against the
/// source document. Optionally set an initial mode with <see cref="SetInitialMode"/>.
/// </description></item>
/// <item><description>
/// <b>Call template</b> — invoke a named template via <see cref="SetInitialTemplate"/>.
/// No source document is required (pass <c>null</c> to <see cref="TransformAsync(string?, CancellationToken)"/>).
/// </description></item>
/// <item><description>
/// <b>Call function</b> — invoke a public stylesheet function via
/// <see cref="SetInitialFunction"/> and <see cref="AddInitialFunctionArgument"/>.
/// </description></item>
/// </list>
/// <para>
/// <b>Thread safety:</b> Instances are lightweight and not thread-safe. Create a new
/// <c>XsltTransformer</c> for each transformation rather than sharing one across threads.
/// </para>
/// <para>
/// <b>Basic usage:</b>
/// </para>
/// <example>
/// <code>
/// var transformer = new XsltTransformer();
/// await transformer.LoadStylesheetAsync(myXsltString);
/// transformer.SetParameter("reportDate", "2025-01-15");
/// string result = await transformer.TransformAsync(inputXml);
/// </code>
/// </example>
/// <para>
/// <b>Using initial-template invocation (no source document):</b>
/// </para>
/// <example>
/// <code>
/// var transformer = new XsltTransformer();
/// await transformer.LoadStylesheetAsync(generatorStylesheet);
/// transformer.SetInitialTemplate("main");
/// string result = await transformer.TransformAsync(null);
/// </code>
/// </example>
/// </remarks>
/// <seealso cref="XsltException"/>
public sealed class XsltTransformer
{
    // The loaded stylesheet: from LoadStylesheetAsync, or the CompiledStylesheet this transformer
    // was created from. Shared, read only, with every other transformer of that stylesheet.
    private CompiledStylesheet? _compiled;
    private XsltStylesheet? Stylesheet => _compiled?.Stylesheet;

    // The schema provider this transformer made itself, and the resource policy (as an object) of
    // the last stylesheet loaded with it. A load under another policy starts from a new one, as a
    // new transformer would: what the provider holds was read under the earlier policy.
    private PhoenixmlDb.XQuery.XsdSchemaProvider? _defaultProvider;
    private bool _defaultProviderUsed;
    private PhoenixmlDb.XQuery.Security.ResourcePolicy? _defaultProviderPolicy;
    // The provider a compiled stylesheet made itself, which every transformer of it shares, while
    // this transformer still uses it. A load starts a provider of this transformer's own instead.
    private PhoenixmlDb.XQuery.ISchemaProvider? _sharedDefaultProvider;
    private readonly Dictionary<string, object?> _typedParameters = new();
    /// <summary>
    /// Global parameters supplied by QNAME rather than by local name. Separate from
    /// <c>_typedParameters</c> because that one is keyed by the string a caller passed and is
    /// wrapped as a no-namespace QName; there is no string spelling of a namespaced name that
    /// survives that wrapping.
    /// </summary>
    private readonly Dictionary<QName, object?> _typedParametersByQName = new();

    private readonly Dictionary<QName, object?> _initialTemplateParams = new();
    private readonly Dictionary<QName, object?> _initialTunnelParams = new();
    private string? _initialTemplate;
    private string? _initialTemplateNamespace;
    private string? _initialMode;
    private string? _initialModeNamespace;
    private string? _initialFunction;
    private string? _initialFunctionNamespace;
    private readonly List<object?> _initialFunctionArgs = [];
    private Uri? _sourceDocumentUri;
    private Uri? _baseOutputUri;
    private bool _expandXInclude;
    private object? _globalContextItem;

    /// <summary>
    /// A transformer with no stylesheet loaded. Call <see cref="LoadStylesheetAsync"/>, or use
    /// <see cref="CompiledStylesheet.CreateTransformer"/> to get a transformer for a stylesheet
    /// that is compiled once.
    /// </summary>
    public XsltTransformer()
    {
        // Here, not as the property's initializer: a transformer from a compiled stylesheet takes
        // the stylesheet's provider, and would make (and compile the XML namespace's schema for)
        // a default one first.
        SchemaProvider = _defaultProvider = CreateDefaultSchemaProvider();
    }

    /// <summary>A transformer for a compiled stylesheet, with the settings it was compiled with.</summary>
    internal XsltTransformer(CompiledStylesheet compiled)
    {
        _compiled = compiled;
        var options = compiled.Options;
        AllowDtdProcessing = options.AllowDtdProcessing;
        SchemaAware = options.SchemaAware;
        ResourcePolicy = options.ResourcePolicy;
        PreloadedResources = options.PreloadedResources;
        XQueryModules = options.XQueryModules;
        RegexMatchTimeout = options.RegexMatchTimeout;
        SchemaProvider = compiled.SchemaProvider;
        // A provider the host passed in the compile options is the host's, and is used as it is.
        _sharedDefaultProvider = options.SchemaProvider is null ? compiled.SchemaProvider : null;
        ApplyStaticParameters(options.StaticParameters);
    }

    /// <summary>
    /// When <c>true</c>, the string and node transform overloads evaluate against an in-memory tree
    /// even when the stylesheet's initial mode is streamable, instead of taking the streaming
    /// pass. Off by default.
    /// </summary>
    public bool DisableStreaming { get; set; }

    /// <summary>
    /// Whether stylesheets are compiled as by a schema-aware processor. True by default: a
    /// <c>type</c> attribute and <c>validation="strict"</c> are accepted in any stylesheet, and
    /// validate against the built-in types and the schemas of <see cref="SchemaProvider"/>. Set
    /// to false for the behaviour of a basic XSLT processor (XSLT 3.0 §27.1): those attributes
    /// are refused with XTSE1660 in a stylesheet that has no <c>xsl:import-schema</c>. Read when
    /// a stylesheet is loaded.
    /// </summary>
    public bool SchemaAware { get; set; } = true;

    /// <summary>
    /// Validation of the source document before the transformation
    /// (<see cref="Ast.ValidationMode.Strict"/> or <see cref="Ast.ValidationMode.Lax"/>),
    /// against the schemas of <see cref="SchemaProvider"/>: the schemas the stylesheet imports,
    /// and any the host added to the provider. The nodes of a validated source have the type
    /// annotations of the schema. Null, the default, leaves the source untyped. See
    /// <see cref="XsltTransformOptions.SourceValidation"/>.
    /// </summary>
    public Ast.ValidationMode? SourceValidation { get; set; }

    /// <summary>
    /// Validation of the documents the transformation reads with <c>fn:doc</c>,
    /// <c>document()</c> and <c>fn:collection</c>, against the schemas of
    /// <see cref="SchemaProvider"/>. Null, the default, reads them untyped. See
    /// <see cref="XsltTransformOptions.DocumentValidation"/>.
    /// </summary>
    public Ast.ValidationMode? DocumentValidation { get; set; }

    /// <summary>
    /// The implicit timezone of each transformation: the timezone a date, time or dateTime
    /// with none of its own is taken to be in, and the timezone of <c>current-dateTime()</c>.
    /// Null, the default, is the timezone of the machine. <see cref="TimeSpan.Zero"/> gives the
    /// same result on every machine. See <see cref="XsltTransformOptions.ImplicitTimezone"/>.
    /// </summary>
    public TimeSpan? ImplicitTimezone { get; set; }

    /// <summary>
    /// A template rule of a streamable mode, or the body of an <c>xsl:source-document</c> with
    /// <c>streamable="yes"</c>, that is not guaranteed-streamable makes the transformation fail
    /// with XTSE3430, as XSLT 3.0 §19.10 requires of a streaming processor. By default that is
    /// reported only where the rules of §19.8 that the engine models are certain of it; where the
    /// answer depends on a construct the analysis does not model, the engine runs the rule on a
    /// buffered copy of the matched subtree, or on a tree, and the result is the same. When
    /// <c>true</c>, those are reported too. Neither applies together with
    /// <see cref="DisableStreaming"/>, which asks for tree evaluation, or with
    /// <see cref="StreamingFallback"/>, which asks for a buffer.
    /// </summary>
    /// <remarks>
    /// <para>The check is the posture and sweep analysis of XSLT 3.0 §19.8. A template rule is
    /// reported when the transformation starts; an <c>xsl:source-document</c> body when that
    /// instruction runs, so that one in a template that is never called is not an error.</para>
    /// <para>It accepts a little more than the specification guarantees, where the engine is
    /// known to give the right result: a union of two child selections, one branch of
    /// <c>xsl:fork</c> that returns streamed nodes while no other branch reads the input, and
    /// <c>current-group()</c> anywhere in a group of copied nodes. It does not check the body of
    /// a stylesheet function against its <c>streamability</c> category, nor that
    /// <c>xsl:apply-templates</c> names a streamable mode.</para>
    /// </remarks>
    public bool StrictStreamability { get; set; }

    /// <summary>
    /// When <c>true</c>, a template rule of a streamable mode, or the body of an
    /// <c>xsl:source-document</c> with <c>streamable="yes"</c>, that is not guaranteed-streamable
    /// runs on a buffered copy of the matched subtree, or on a tree, instead of failing with
    /// XTSE3430: the third option of XSLT 3.0 §19.10, to stream what can be streamed. Off by
    /// default. It takes precedence over <see cref="StrictStreamability"/>.
    /// </summary>
    /// <remarks>
    /// <para>The memory such a construct needs then grows with the part of the input it buffers,
    /// up to the whole document. Constructs that are guaranteed-streamable stream as before.</para>
    /// <para>It covers the analysis of template rules and of <c>xsl:source-document</c> bodies
    /// made when the transformation starts, whose XTSE3430 message names this setting. The
    /// checks made when the stylesheet is compiled (streamable accumulators, stylesheet
    /// functions with a streamability category, streamable attribute sets, merge sources, the
    /// match patterns of a streamable mode, and some shapes of template bodies) are not
    /// affected; their messages do not name it.</para>
    /// <para>Saxon-EE has a setting of the same purpose, the streamingFallback feature.</para>
    /// </remarks>
    public bool StreamingFallback { get; set; }

    /// <summary>
    /// When <c>true</c>, a transformation of a stylesheet with a streamable initial mode that
    /// reads its input into memory, in place of streaming it, reports why (the construct and its
    /// location) to <see cref="WarningListener"/>. Default <c>false</c>.
    /// </summary>
    /// <remarks>
    /// <para>At most one warning for the principal input, which starts <c>XSLT streaming: the
    /// input was read into memory:</c>, plus one for each <c>xsl:source-document</c> with
    /// <c>streamable="yes"</c> that reads its document into memory, which starts
    /// <c>XSLT streaming: the document</c>. The causes for the principal input: a construct of a
    /// template rule of a streamable mode that this processor cannot evaluate while streaming; the
    /// start at a named template or a function; validation of the input
    /// (<see cref="SourceValidation"/>); XInclude expansion of the input
    /// (<see cref="EnableXInclude"/>). For an <c>xsl:source-document</c>: a construct of its body
    /// that this processor cannot evaluate while streaming. Nothing is reported when
    /// <see cref="DisableStreaming"/> is set.</para>
    /// <para>Under <see cref="StrictStreamability"/>, a construct that the rules of XSLT 3.0 §19.8
    /// find guaranteed-streamable but that this processor cannot evaluate while streaming is an
    /// error, phx:XTSE9430 (phx:XTDE9430 for an <c>xsl:source-document</c>), in place of the
    /// warning, unless <see cref="StreamingFallback"/> is set. The other causes give the warning
    /// only. The xslt command line sets this property with <c>--stream</c>.</para>
    /// </remarks>
    public bool StreamingFallbackWarnings { get; set; }

    /// <summary>
    /// The W3C harness only: under <see cref="StrictStreamability"/>, read the input into memory
    /// in place of phx:XTSE9430 and phx:XTDE9430 (<see cref="XsltTransformOptions.ReadWholeUnderStrictStreamability"/>).
    /// </summary>
    internal bool ReadWholeUnderStrictStreamability { get; set; }
    private bool _allowRemoteXInclude;
    private PhoenixmlDb.Core.Xml.IXmlResourceResolver? _xIncludeResolver;
    private string? _sourceSelect;
    private string? _initialModeSelect;
    // fn:transform's initial-match-selection as items (XsltTransformFunction passes them the same way).
    private object? _initialModeSelectValue;
    private readonly Dictionary<string, List<string>> _collections = new();

    /// <summary>
    /// Secondary result documents produced by <c>xsl:result-document</c>, keyed by the
    /// <c>href</c> attribute value.
    /// </summary>
    /// <remarks>
    /// <para>
    /// This dictionary is repopulated after each call to <see cref="TransformAsync(string?, CancellationToken)"/>.
    /// Each entry maps the <c>href</c> URI from an <c>xsl:result-document</c> instruction
    /// to the serialized output string for that document.
    /// </para>
    /// <para>
    /// A common pattern is to iterate over the entries and write each to a separate file:
    /// </para>
    /// <example>
    /// <code>
    /// string primary = await transformer.TransformAsync(inputXml);
    /// File.WriteAllText("output/main.html", primary);
    ///
    /// foreach (var (href, content) in transformer.SecondaryResultDocuments)
    /// {
    ///     File.WriteAllText($"output/{href}", content);
    /// }
    /// </code>
    /// </example>
    /// </remarks>
    public IReadOnlyDictionary<string, string> SecondaryResultDocuments { get; private set; }
        = new Dictionary<string, string>();

    /// <summary>
    /// The principal result of the last transformation as a tree, with the type annotations
    /// that validation gave it, when the whole result was validated as it was built (an
    /// element with <c>xsl:validation</c>, <c>validation=</c> or <c>type=</c> at its top);
    /// null otherwise. The serialized result is text, and text read again is untyped.
    /// </summary>
    public XsltResultTree? PrincipalResultTree { get; private set; }

    /// <summary>
    /// Controls whether DTD processing is allowed when loading stylesheets.
    /// Default is <c>false</c> (DTDs are ignored) for security.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When <c>false</c>, stylesheets containing <c>&lt;!DOCTYPE&gt;</c> declarations will have
    /// DTDs ignored. Entity references in the stylesheet will not be expanded.
    /// </para>
    /// <para>
    /// Set to <c>true</c> only if you trust the stylesheet source and need DTD entity expansion
    /// (e.g., stylesheets that define shorthand entities via internal DTD subsets). When enabled,
    /// entity expansion is limited to 1,000,000 characters to mitigate entity expansion attacks.
    /// </para>
    /// </remarks>
    public bool AllowDtdProcessing { get; set; }

    /// <summary>
    /// Maximum number of secondary result documents allowed per transformation.
    /// Default is 1000. Set to 0 for unlimited.
    /// </summary>
    public int MaxResultDocuments { get; set; } = 1000;

    /// <summary>
    /// True when the last transformation read its principal input by streaming it; false when
    /// the input was read whole into an in-memory tree, or no transformation has run.
    /// </summary>
    /// <remarks>
    /// A streamable stylesheet does not always stream. The input is read whole when the
    /// stylesheet starts at a named template or a function, when <see cref="DisableStreaming"/>
    /// is set, and when the rule for the document node does something that the streaming pass
    /// cannot do correctly. <see cref="HasStreamableMode"/> tells what the stylesheet declares;
    /// this property tells what the last transformation did. It is reset at the start of each
    /// transformation and set at its end, also when it fails: true then if the input was being
    /// streamed when the error came.
    /// </remarks>
    public bool LastTransformStreamed { get; private set; }

    /// <summary>
    /// Keep the principal result of each transformation as the markup of its tree, before it is
    /// serialized, in <see cref="LastResultMarkup"/>. For the W3C harness, which asserts on the
    /// result tree where a case asks for it, also when the stylesheet serializes it as text.
    /// </summary>
    internal bool KeepResultMarkup { get; set; }

    /// <summary>The principal result of the last transformation as the markup of its tree, when <see cref="KeepResultMarkup"/> is set.</summary>
    internal string? LastResultMarkup { get; private set; }

    /// <summary>
    /// True when the loaded stylesheet declares at least one streamable mode (either an
    /// explicit <c>&lt;xsl:mode streamable="yes"/&gt;</c> declaration or a streamable
    /// default mode). The CLI uses this signal to auto-select the streaming
    /// transform path for file inputs — non-streamable stylesheets always run on the
    /// materialising path. Returns false if no stylesheet is loaded yet.
    /// </summary>
    public bool HasStreamableMode
    {
        get
        {
            if (_compiled == null) return false;
            foreach (var mode in _compiled.Stylesheet.Modes.Values)
                if (mode.Streamable) return true;
            return false;
        }
    }

    /// <summary>
    /// Optional resource security policy. When set, controls which URIs the stylesheet can access
    /// via <c>doc()</c>, <c>unparsed-text()</c>, <c>collection()</c>, <c>xsl:result-document</c>,
    /// and <c>xsl:import</c>/<c>xsl:include</c>.
    /// See <see cref="PhoenixmlDb.XQuery.Security.ResourcePolicy.ServerDefault"/> for a secure server configuration.
    /// </summary>
    public PhoenixmlDb.XQuery.Security.ResourcePolicy? ResourcePolicy { get; set; }

    /// <summary>
    /// The serialization methods a transformation may deliver results in, or <c>null</c> (the
    /// default) for any; see <see cref="XsltTransformOptions.AllowedOutputMethods"/>. Enforced
    /// against the method each result is actually serialized with, so it also covers the
    /// default-method rule and a run-time <c>method</c> on <c>xsl:result-document</c>.
    /// </summary>
    public IReadOnlySet<OutputMethod>? AllowedOutputMethods { get; set; }

    /// <summary>
    /// The loaded stylesheet's <c>xsl:output</c> declarations, named and unnamed, including those
    /// of imported and included modules (merged by import precedence). Empty before
    /// <c>LoadStylesheetAsync</c>. Declarations in packages brought in by <c>xsl:use-package</c>
    /// are not listed: they apply only to <c>xsl:result-document</c> within that package, and
    /// <see cref="AllowedOutputMethods"/> still governs them.
    /// </summary>
    public IReadOnlyList<XsltOutputDeclaration> OutputDeclarations =>
        Stylesheet is null
            ? []
            : Stylesheet.Outputs.Select(o => new XsltOutputDeclaration(o.Name, o.Method, o.EffectiveMethod)).ToList();

    /// <summary>
    /// Longest a single regular-expression operation may run before it is abandoned; see
    /// <see cref="XsltTransformOptions.RegexMatchTimeout"/>. Default: <c>null</c> (no engine timeout).
    /// Also bounds schema pattern facets: see
    /// <see cref="PhoenixmlDb.XQuery.XsdSchemaProvider.PatternMatchTimeout"/>.
    /// </summary>
    public TimeSpan? RegexMatchTimeout { get; set; }

    /// <summary>
    /// Functions the host supplies to stylesheets loaded by this transformer; see
    /// <see cref="XsltCompileOptions.HostFunctions"/>. Set before loading. Default: none.
    /// </summary>
    public IReadOnlyList<XsltHostFunction>? HostFunctions { get; set; }

    /// <summary>
    /// Longest string one string-building operation may produce; see
    /// <see cref="XsltTransformOptions.MaxStringLength"/>. Default: <c>null</c> (no limit).
    /// </summary>
    public int? MaxStringLength { get; set; }

    /// <summary>
    /// How deep the stylesheet's calls may nest: <c>xsl:apply-templates</c>, <c>xsl:call-template</c>
    /// that is not a tail call, and stylesheet functions; see
    /// <see cref="XsltTransformOptions.MaxRecursionDepth"/>. Default: 2,500.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">The value is less than 1.</exception>
    public int MaxRecursionDepth
    {
        get => _maxRecursionDepth;
        set
        {
            ArgumentOutOfRangeException.ThrowIfLessThan(value, 1);
            _maxRecursionDepth = value;
        }
    }

    private int _maxRecursionDepth = XsltTransformOptions.DefaultMaxRecursionDepth;

    /// <summary>
    /// Pre-fetched contents for URIs that <c>xsl:import</c> / <c>xsl:include</c> /
    /// <c>fn:doc()</c> would otherwise need to fetch over HTTP synchronously.
    /// Required on Blazor WebAssembly, which cannot block the calling thread; ignored
    /// on runtimes that can. Async-fetch the resources in your host code (via
    /// <see cref="System.Net.Http.HttpClient"/> with <c>await</c> or via JS interop)
    /// and assign before calling <see cref="LoadStylesheetAsync"/>.
    /// See <see cref="PreloadedResources"/> for a usage example.
    /// </summary>
    public PreloadedResources? PreloadedResources { get; set; }

    /// <summary>
    /// XQuery library modules for <c>fn:load-xquery-module</c>, by module namespace URI: the
    /// module files to load when a call names that namespace without location hints. Like a
    /// query's own module map, these are the host's choice and are not checked against
    /// <see cref="ResourcePolicy"/>.
    /// </summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>>? XQueryModules { get; set; }

    /// <summary>
    /// Schema provider for schema-aware processing. Defaults to a fresh
    /// <see cref="PhoenixmlDb.XQuery.XsdSchemaProvider"/> with no schemas loaded;
    /// any <c>xsl:import-schema</c> declarations encountered while loading a
    /// stylesheet are routed to this provider via
    /// <see cref="PhoenixmlDb.XQuery.ISchemaProvider.ImportSchema(string, System.Collections.Generic.IReadOnlyList{string}?)"/>.
    /// </summary>
    /// <remarks>
    /// Replace with a custom <see cref="PhoenixmlDb.XQuery.ISchemaProvider"/> implementation
    /// (e.g. RelaxNG-backed, Schematron-derived, in-memory) before calling
    /// <see cref="LoadStylesheetAsync"/>. Set to <c>null</c> to disable schema features
    /// entirely (rare opt-out — every <c>schema-element/attribute</c> reference becomes
    /// XPST0008 and every <c>validation="strict"</c> raises a runtime error).
    /// </remarks>
    public PhoenixmlDb.XQuery.ISchemaProvider? SchemaProvider { get; set; }

    // XSD 1.0 §4.2.6.2: a schema may import the XML namespace with no schemaLocation, because
    // every processor is expected to already know it. System.Xml knows only part of it (not
    // xml:id), and a schema that referred to the rest took the whole xsl:import-schema down
    // with XQST0059. The W3C streaming tests' loans.xsd is of this shape.
    //
    // The DEFAULT provider only: a caller who supplies their own ISchemaProvider owns what is
    // in it. The provider is told to know the namespace, and is not handed the schema as one
    // more schema in its set: with anything in its set it took nothing from the cache of
    // compiled schemas, so every XsltTransformer compiled each imported schema again
    // (xslt#355).
    internal static PhoenixmlDb.XQuery.XsdSchemaProvider CreateDefaultSchemaProvider()
        => new() { KnowsXmlNamespace = true };

    /// <summary>For a test: whether the schemas in use are a compiled set from the cache, which other transformers share.</summary>
    internal bool UsesSharedSchemaSetForTest
        => SchemaProvider is PhoenixmlDb.XQuery.XsdSchemaProvider { UsesSharedSet: true };

    /// <summary>For a test: the schema set in use.</summary>
    internal System.Xml.Schema.XmlSchemaSet? SchemaSetForTest
        => (SchemaProvider as PhoenixmlDb.XQuery.XsdSchemaProvider)?.SchemaSetForTest;

    // Upper bound on stylesheet element-nesting, a little above StylesheetParser.MaxNestingDepth
    // (the binding limit the instruction/executor passes enforce) so it never rejects a stylesheet
    // those passes would accept, while keeping every recursive pass shallow enough to be stack-safe.
    private const int MaxParseNestingDepth = StylesheetParser.MaxNestingDepth + 10;

    // Iteratively (via XmlReader.Depth — no recursion, so this scan cannot itself overflow) reject a
    // stylesheet nested past MaxParseNestingDepth with a catchable error, before any recursive pass
    // touches it. Uses the same DTD/entity posture as the real parse so it never rejects otherwise-
    // valid input; a malformed stylesheet surfaces its normal error from the real parser below.
    internal static void GuardStylesheetNestingDepth(string stylesheetXml)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Parse,
            MaxCharactersFromEntities = 1_000_000,
            XmlResolver = null,
        };
        try
        {
            using var reader = XmlReader.Create(new StringReader(stylesheetXml), settings);
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.Element && reader.Depth > MaxParseNestingDepth)
                {
                    throw new XsltException(
                        $"Stylesheet nesting depth exceeds the maximum of {MaxParseNestingDepth}.");
                }
            }
        }
        catch (XmlException)
        {
            // Not our concern here — let the real parser produce its normal diagnostic.
        }
    }

    /// <summary>
    /// Compiles and loads an XSLT stylesheet from its XML source text.
    /// </summary>
    /// <param name="stylesheetXml">
    /// The complete XSLT stylesheet as an XML string. Must be well-formed XML with an
    /// <c>xsl:stylesheet</c> or <c>xsl:transform</c> root element.
    /// </param>
    /// <param name="baseUri">
    /// Base URI used to resolve relative references in <c>xsl:import</c>, <c>xsl:include</c>,
    /// and the <c>doc()</c> / <c>document()</c> functions. If <c>null</c>, relative URIs
    /// cannot be resolved and will cause an error.
    /// </param>
    /// <param name="staticParams">
    /// XSLT 3.0 static parameters (<c>xsl:param</c> with <c>static="yes"</c>). These are
    /// evaluated at compile time and can influence conditional compilation via
    /// <c>xsl:use-when</c> and <c>static-params</c>. Keys are parameter local names;
    /// values are string representations.
    /// </param>
    /// <param name="packageCatalog">
    /// Maps XSLT 3.0 package names to available versions and file paths, enabling
    /// <c>xsl:use-package</c> to locate and load package dependencies. Each key is a
    /// package name URI; the value is a list of <c>(Version, FilePath)</c> tuples.
    /// </param>
    /// <param name="packageVersionResolution">
    /// Policy for choosing among multiple package versions that satisfy an
    /// <c>xsl:use-package/@package-version</c> range. Defaults to
    /// <see cref="PackageVersionResolution.Highest"/>.
    /// </param>
    /// <returns>
    /// A task that completes when the stylesheet is loaded. HTTP-resolved imports are fetched
    /// first. The parse, including static expressions such as use-when, then runs on a dedicated
    /// large-stack thread (as transformations do), so the calling thread is not held while it runs.
    /// On browser-wasm, which cannot start threads, the parse runs inline.
    /// </returns>
    /// <remarks>
    /// <b>Which thread your code resumes on.</b> Since 2.6.0 the parse runs on another thread, so
    /// code after <c>await</c> resumes on the captured
    /// <see cref="System.Threading.SynchronizationContext"/> when there is one, otherwise on a
    /// thread-pool thread. In 2.5.1 the parse ran inline and the task usually completed on the
    /// calling thread, so a host with no synchronization context (a plugin called from a native
    /// message loop) stayed on its UI thread; it no longer does, and must marshal UI work back
    /// itself, exactly as after <see cref="TransformAsync(string?, CancellationToken)"/>
    /// (xslt#309).
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="stylesheetXml"/> is <c>null</c>.</exception>
    /// <exception cref="XsltException">The stylesheet contains syntax errors or invalid XSLT constructs.</exception>
    public async Task LoadStylesheetAsync(string stylesheetXml, Uri? baseUri = null,
        Dictionary<string, string>? staticParams = null,
        Dictionary<string, List<(string? Version, string FilePath)>>? packageCatalog = null,
        PackageVersionResolution packageVersionResolution = PackageVersionResolution.Highest)
    {
        ArgumentNullException.ThrowIfNull(stylesheetXml);
        // The provider this transformer made is kept while the policy is the same object; under
        // another policy the load starts from a new one. A provider the host set is the host's.
        // The fields change only when the load succeeds: a failed load keeps the stylesheet and
        // the provider it had.
        var schemaProvider = SchemaProvider;
        PhoenixmlDb.XQuery.XsdSchemaProvider? freshProvider = null;
        // A transformer of a compiled stylesheet holds the provider the stylesheet made, which its
        // other transformers read: the load starts one of its own, as a new transformer has.
        if (_sharedDefaultProvider is not null && ReferenceEquals(schemaProvider, _sharedDefaultProvider))
            schemaProvider = freshProvider = CreateDefaultSchemaProvider();
        if (_defaultProvider is not null && ReferenceEquals(schemaProvider, _defaultProvider)
            && _defaultProviderUsed && !ReferenceEquals(_defaultProviderPolicy, ResourcePolicy))
            schemaProvider = freshProvider = CreateDefaultSchemaProvider();
        var options = new XsltCompileOptions
        {
            AllowDtdProcessing = AllowDtdProcessing,
            SchemaAware = SchemaAware,
            ResourcePolicy = ResourcePolicy,
            PreloadedResources = PreloadedResources,
            XQueryModules = XQueryModules,
            RegexMatchTimeout = RegexMatchTimeout,
            HostFunctions = HostFunctions,
            StaticParameters = staticParams,
            PackageVersionResolution = packageVersionResolution,
            SchemaProvider = schemaProvider,
        };
        // This transformer's own provider, which may be null (no schema features), and the
        // caller's dictionaries as they are.
        _compiled = await CompiledStylesheet.CompileCoreAsync(stylesheetXml, baseUri, options, schemaProvider,
            staticParams, packageCatalog, sharedByTransformers: false, CancellationToken.None).ConfigureAwait(false);
        if (freshProvider is not null)
        {
            SchemaProvider = _defaultProvider = freshProvider;
            _sharedDefaultProvider = null;
        }
        if (_defaultProvider is not null && ReferenceEquals(SchemaProvider, _defaultProvider))
        {
            _defaultProviderUsed = true;
            _defaultProviderPolicy = ResourcePolicy;
        }
        ApplyStaticParameters(staticParams);
    }

    // Cross-feed static-param values to the runtime parameter map. A `static="yes"`
    // parameter is resolved at compile time for use-when / shadow attributes, but the
    // same `$debug` variable is also visible at runtime — and consumers expect both
    // sides to see the same overridden value. Without this, `LoadStylesheetAsync(staticParams: { debug: "true" })`
    // would still evaluate `<xsl:param select="false()"/>` at runtime and surface false
    // for `<xsl:if test="$debug">`. Skip names that the caller has already explicitly set
    // via SetParameter, so user-provided typed values take precedence over the string
    // form supplied here.
    private void ApplyStaticParameters(IReadOnlyDictionary<string, string>? staticParams)
    {
        if (staticParams is null)
            return;
        foreach (var (name, value) in staticParams)
        {
            if (!_typedParameters.ContainsKey(name))
                _typedParameters[name] = ParseExternalParamValue(value);
        }
    }

    /// <summary>
    /// Same value-parsing heuristics as <c>StylesheetParser.PopulateExternalStaticParams</c>:
    /// recognise XPath-shaped literals, bare booleans, and numeric strings, falling through
    /// to <c>xs:untypedAtomic</c> for free-form strings. Keeps the runtime-side variable in
    /// sync with what the static-param resolver decided about the same value.
    /// </summary>
    private static object? ParseExternalParamValue(string value)
    {
        var v = value.Trim();
        if ((v.StartsWith('\'') && v.EndsWith('\'')) || (v.StartsWith('"') && v.EndsWith('"')))
            return v[1..^1];
        if (v is "true()" or "false()") return v == "true()";
        if (v == "()") return null;
        if (v.Equals("true", StringComparison.Ordinal) || v.Equals("false", StringComparison.Ordinal))
            return v == "true";
        if (long.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var l))
            return l;
        // An integer past the range of long is an xs:integer too: it became an xs:double.
        if (System.Numerics.BigInteger.TryParse(v, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var big))
            return big;
        if (double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d))
            return d;
        return new Xdm.XsUntypedAtomic(value);
    }

    /// <summary>
    /// Forwards every captured <c>xsl:import-schema</c> declaration to the registered
    /// <see cref="SchemaProvider"/>. Schema-location URIs are resolved against the
    /// stylesheet base URI before being handed to the provider so relative hints work.
    /// </summary>
    internal static void ResolveSchemaImports(XsltStylesheet stylesheet, Uri? baseUri,
        PhoenixmlDb.XQuery.ISchemaProvider? schemaProvider, TimeSpan? regexMatchTimeout,
        PhoenixmlDb.XQuery.Security.ResourcePolicy? resourcePolicy)
    {
        if (schemaProvider is null) return;
        // Compiling a schema already matches its own values against its pattern facets, so the
        // provider has to hold the limit before the first import.
        if (regexMatchTimeout is { } regexLimit)
            schemaProvider.LimitPatternMatchTime(regexLimit);
        // Walk imported and included stylesheets too — import-schema can appear in any module.
        foreach (var import in EnumerateAllSchemaImports(stylesheet))
        {
            // A bare <xsl:import-schema/> with no namespace and no location hints is a
            // marker that puts the parser into schema-aware mode (suppresses XTSE1660 on
            // validation= attributes) without actually loading anything. Don't forward it
            // to the provider — that would fail with XQST0059 since there's nothing to load.
            // An xs:schema child with no target namespace is not that marker: it was taken for
            // one and never loaded, so validation against it found no declaration at all, and
            // strict validation passed with nothing checked.
            if (string.IsNullOrEmpty(import.TargetNamespace) && import.SchemaLocations.Count == 0
                && import.InlineSchema is null)
                continue;
            if (import.InlineSchema is { } inlineSchema)
            {
                // The text is in the stylesheet, so what it includes or imports by a relative
                // location is relative to the stylesheet, and goes through the policy.
                try
                {
                    schemaProvider.AddSchemaText(import.TargetNamespace, inlineSchema,
                        baseUri is { IsAbsoluteUri: true } ? baseUri : null, resourcePolicy, import.ModuleUri);
                }
                catch (NotSupportedException)
                {
                    throw new XsltException(
                        $"XTSE0220: xsl:import-schema for namespace '{import.TargetNamespace}' has an xs:schema child, which the registered schema provider cannot load",
                        import.Location);
                }
                catch (PhoenixmlDb.XQuery.SchemaException ex)
                {
                    // An inline schema that does not compile is a synthetic schema document that
                    // breaks the schema construction constraints: XTSE0220 (§3.15), not XQuery's
                    // XQST0059 (W3C error-0220a: two global declarations of one element).
                    var code = ex.ErrorCode == "XQST0059" ? "XTSE0220" : ex.ErrorCode;
                    throw new XsltException(
                        $"{code}: xsl:import-schema failed for namespace '{import.TargetNamespace}': {ex.Message}",
                        import.Location);
                }
                continue;
            }
            var resolved = ResolveLocations(import.SchemaLocations, baseUri);
            // Where the host's resolver is the only source of resources, the location is only a
            // name to ask it by: nothing is opened at it, so the import rules, which say where the
            // engine may fetch from, do not apply. With no rule at all the import failed here
            // before the resolver was ever asked, while xsl:import, doc() and fn:transform under
            // the same policy were served by it.
            if (resourcePolicy is { ResourceResolver.SuppliesAllContent: true })
            {
            }
            else if (resourcePolicy is { } policy && resolved is { Count: > 0 })
            {
                // Each location must be one the policy allows importing from; the provider then
                // checks every document the schema itself includes or imports.
                var allowed = new List<string>(resolved.Count);
                foreach (var location in resolved)
                {
                    if (policy.TryAuthorize(location, PhoenixmlDb.XQuery.Security.ResourceAccessKind.ImportStylesheet, baseUri) is { } ok)
                        allowed.Add(ok.AbsoluteUri);
                }
                if (allowed.Count == 0)
                    throw new XsltException(
                        $"XTSE0220: xsl:import-schema for namespace '{import.TargetNamespace}': no schema location is allowed by the resource policy",
                        import.Location);
                resolved = allowed;
            }
            try
            {
                schemaProvider.ImportSchema(import.TargetNamespace, resolved, resourcePolicy, import.ModuleUri);
            }
            catch (PhoenixmlDb.XQuery.SchemaException ex)
            {
                throw new XsltException(
                    $"{ex.ErrorCode}: xsl:import-schema failed for namespace '{import.TargetNamespace}': {ex.Message}",
                    import.Location);
            }
        }
    }

    /// <summary>
    /// A schema type an <c>as</c> type names, element(*, T) or attribute(*, T), must be a type of
    /// the schemas in scope: XPST0008 otherwise (W3C context-item-903). Without a schema provider
    /// none is in scope. It went unchecked, and the template failed when called, with XTTE0590
    /// for a context item that could never match.
    /// </summary>
    internal static void RequireKnownSchemaTypes(XsltStylesheet stylesheet, PhoenixmlDb.XQuery.ISchemaProvider? schemaProvider)
    {
        foreach (var (ns, local, location) in stylesheet.SchemaTypeReferences)
        {
            if (schemaProvider is { } provider && provider.HasSchemaType(ns, local))
                continue;
            throw new XsltException(
                $"XPST0008: The type Q{{{ns}}}{local} is not a type of the schemas in scope", location);
        }
        // An atomic or union type an `as` names (as="my:t", as="t"): XPST0051 unless a schema in
        // scope defines it (XPath 3.1 §2.5.4; Saxon "Unknown simple type"). It was accepted, and
        // the value was kept as it was (xslt#550).
        foreach (var (ns, local, location) in stylesheet.AtomicTypeReferences)
        {
            if (schemaProvider is { } provider
                && (provider.GetSchemaSimpleType(ns, local) is not null || provider.HasSchemaType(ns, local)))
                continue;
            throw new XsltException(
                $"XPST0051: Q{{{ns}}}{local} is not an atomic or union type of the schemas in scope", location);
        }
    }

    private static IEnumerable<XsltSchemaImport> EnumerateAllSchemaImports(XsltStylesheet stylesheet)
    {
        foreach (var imp in stylesheet.SchemaImports) yield return imp;
        foreach (var inc in stylesheet.Includes)
            foreach (var imp in EnumerateAllSchemaImports(inc))
                yield return imp;
        foreach (var imp in stylesheet.Imports)
            foreach (var s in EnumerateAllSchemaImports(imp))
                yield return s;
    }

    private static IReadOnlyList<string>? ResolveLocations(IReadOnlyList<string> locations, Uri? baseUri)
    {
        if (locations.Count == 0) return null;
        if (baseUri is null) return locations;
        var result = new List<string>(locations.Count);
        foreach (var loc in locations)
        {
            // file:/path (one slash) is an absolute URI (RFC 8089) that System.Uri refuses; it
            // was taken for a relative location.
            if (PhoenixmlDb.XQuery.Security.ResourcePolicy.Resolve(loc) is { IsFile: true } oneSlash
                && loc.StartsWith("file:/", StringComparison.OrdinalIgnoreCase))
            {
                result.Add(oneSlash.LocalPath);
                continue;
            }
            if (Uri.TryCreate(baseUri, loc, out var resolved))
                result.Add(resolved.IsFile ? resolved.LocalPath : resolved.ToString());
            else
                result.Add(loc);
        }
        return result;
    }

    /// <summary>
    /// Sets a stylesheet parameter with a string value.
    /// </summary>
    /// <param name="name">
    /// The local name of an <c>xsl:param</c> declared at the top level of the stylesheet.
    /// </param>
    /// <param name="value">
    /// The string value to bind. The value is supplied as <c>xs:untypedAtomic</c>,
    /// which means it will be automatically promoted during comparisons — for example,
    /// comparing it to an <c>xs:double</c> will succeed without an explicit cast.
    /// </param>
    /// <remarks>
    /// <para>
    /// If you need the parameter to carry a specific XDM type (e.g., <c>xs:integer</c>
    /// or <c>xs:boolean</c>), use the <see cref="SetParameter(string, object?)"/> overload
    /// with a typed .NET value such as <see cref="int"/> or <see cref="bool"/>.
    /// </para>
    /// </remarks>
    public void SetParameter(string name, string value)
    {
        // External string parameters are xs:untypedAtomic per XSLT §9.3,
        // enabling automatic promotion to xs:double for arithmetic
        _typedParameters[name] = new Xdm.XsUntypedAtomic(value);
    }

    /// <summary>
    /// Sets the global context item to the document node of an XML document: the context item
    /// while global variables and parameters are evaluated (XSLT 3.0 §2.3.2, §5.4.1). It applies
    /// to each later transformation.
    /// </summary>
    /// <param name="documentXml">The XML document. <c>null</c> removes the global context item.</param>
    /// <param name="documentUri">The document's URI, used as its base URI and document URI. Optional.</param>
    /// <remarks>
    /// <para>
    /// The global context item is separate from the source. When the initial mode is streamable
    /// and <see cref="DisableStreaming"/> is off, a streamed source is not the global context item,
    /// so a global variable that reads the context item raises XPDY0002, and a stylesheet with
    /// <c>xsl:global-context-item use="required"</c> raises XTDE3086, unless a global context
    /// item is set here. With <see cref="DisableStreaming"/>, an item set here also takes the
    /// place of the source as the global context item.
    /// </para>
    /// <para>
    /// A C# <see cref="string"/> argument selects this overload, so the string is read as XML.
    /// To make an <c>xs:string</c> value the global context item, call
    /// <see cref="SetGlobalContextItem(object?)"/> with the argument typed as <see cref="object"/>.
    /// <see cref="SetParameter(string, string)"/> and <see cref="SetParameter(string, object?)"/>
    /// follow the same rule: the string overload interprets the text, the object overload keeps the value.
    /// </para>
    /// </remarks>
    /// <exception cref="System.Xml.XmlException"><paramref name="documentXml"/> is not well-formed XML.</exception>
    public void SetGlobalContextItem(string? documentXml, Uri? documentUri = null)
    {
        if (documentXml == null)
        {
            _globalContextItem = null;
            return;
        }
        // Reject malformed XML here, where the caller can see it; the engine parses it again into
        // each transformation's own node store.
        Engine.XsltTransformEngine.LoadExternalXml(documentXml);
        _globalContextItem = new Engine.XsltTransformEngine.CrossStoreNodeRef(
            documentXml, IsElement: false, DocumentUri: documentUri?.AbsoluteUri, External: true);
    }

    /// <summary>
    /// Sets the global context item to any item: a node, a map, an array or an atomic value
    /// (XSLT 3.0 §2.3.2, §5.4.1). It applies to each later transformation.
    /// </summary>
    /// <param name="item">
    /// The item. .NET values map to XDM types as for <see cref="SetParameter(string, object?)"/>:
    /// an <see cref="System.Xml.Linq.XDocument"/> or <see cref="System.Xml.XmlDocument"/> becomes a
    /// document node, an <see cref="System.Xml.Linq.XElement"/> or <see cref="System.Xml.XmlElement"/>
    /// an element node, copied into the transformation. <c>null</c> removes the global context item.
    /// </param>
    /// <remarks>
    /// A C# <see cref="string"/> argument selects <see cref="SetGlobalContextItem(string?, Uri?)"/>,
    /// which reads it as XML. To give a string value, type the argument as <see cref="object"/>.
    /// See <see cref="SetGlobalContextItem(string?, Uri?)"/> for how the global context item relates
    /// to a streamed source.
    /// </remarks>
    public void SetGlobalContextItem(object? item) => _globalContextItem = item;

    /// <summary>
    /// Sets a stylesheet parameter with a typed value, preserving its XDM type.
    /// </summary>
    /// <param name="name">
    /// The local name of an <c>xsl:param</c> declared at the top level of the stylesheet.
    /// </param>
    /// <param name="value">
    /// The typed value to bind. .NET types are mapped to XDM types: <see cref="int"/> and
    /// <see cref="long"/> become <c>xs:integer</c>, <see cref="double"/> becomes
    /// <c>xs:double</c>, <see cref="bool"/> becomes <c>xs:boolean</c>, <see cref="decimal"/>
    /// becomes <c>xs:decimal</c>, and <see cref="string"/> becomes <c>xs:untypedAtomic</c>.
    /// An <see cref="System.Xml.Linq.XDocument"/> or <see cref="System.Xml.XmlDocument"/> becomes a document node, and
    /// an <see cref="System.Xml.Linq.XElement"/> or <see cref="System.Xml.XmlElement"/> an element node, copied into
    /// the transformation so XPath can navigate it.
    /// Pass <c>null</c> to set the parameter to an empty sequence.
    /// </param>
    /// <remarks>
    /// Parameters must match <c>xsl:param</c> declarations in the stylesheet. If the
    /// stylesheet declares a parameter with <c>as="xs:integer"</c> and you supply a string,
    /// a type error will occur at runtime.
    /// </remarks>
    public void SetParameter(string name, object? value)
    {
        _typedParameters[name] = value;
    }

    /// <summary>
    /// Sets a global stylesheet parameter whose name is NAMESPACED, preserving its typed value.
    /// </summary>
    /// <param name="name">
    /// The qualified name of a top-level <c>xsl:param</c>. Pass a QName rather than a string:
    /// the string overloads take a LOCAL name and have no spelling for a namespace.
    /// </param>
    /// <param name="value">The typed value to bind, or <c>null</c> for the empty sequence.</param>
    public void SetParameter(QName name, object? value)
    {
        _typedParametersByQName[name] = value;
    }

    /// <summary>
    /// Sets an initial template parameter, passed via <c>xsl:with-param</c> to the initial
    /// template when using call-template invocation.
    /// </summary>
    /// <param name="name">The qualified name matching an <c>xsl:param</c> in the initial template.</param>
    /// <param name="value">The value to bind to the parameter.</param>
    /// <remarks>
    /// These parameters are distinct from stylesheet-level parameters set via
    /// <see cref="SetParameter(string, object?)"/>. They correspond to parameters declared
    /// inside the named template specified by <see cref="SetInitialTemplate"/>.
    /// </remarks>
    public void SetInitialTemplateParameter(QName name, object? value)
    {
        _initialTemplateParams[name] = value;
    }

    /// <summary>
    /// Sets an initial template tunnel parameter, which propagates through the call chain
    /// without being explicitly declared at each level.
    /// </summary>
    /// <param name="name">The qualified name of the tunnel parameter.</param>
    /// <param name="value">The value to bind to the tunnel parameter.</param>
    /// <remarks>
    /// Tunnel parameters are an XSLT 2.0+ feature that allows values to "tunnel" through
    /// intermediate template calls to deeply nested templates that declare matching
    /// <c>xsl:param tunnel="yes"</c> parameters.
    /// </remarks>
    public void SetInitialTunnelParameter(QName name, object? value)
    {
        _initialTunnelParams[name] = value;
    }

    /// <summary>
    /// Sets the initial named template for call-template invocation.
    /// </summary>
    /// <param name="name">
    /// The template name. For templates in a namespace, use either a prefixed name
    /// (e.g., <c>"my:main"</c>) with the namespace URI in <paramref name="namespaceUri"/>,
    /// or just the local name with the namespace URI.
    /// </param>
    /// <param name="namespaceUri">
    /// The namespace URI of the template, or <c>null</c> for templates in no namespace.
    /// </param>
    /// <remarks>
    /// <para>
    /// When an initial template is set, the transformation begins by calling that named
    /// template rather than applying templates to the source document. This means the
    /// <c>inputXml</c> parameter of <see cref="TransformAsync(string?, CancellationToken)"/> can be <c>null</c> —
    /// the template generates output without needing a source document.
    /// </para>
    /// <para>
    /// The conventional entry-point template name is <c>"xsl:initial-template"</c>
    /// (in the XSLT namespace), which is the XSLT 3.0 default initial template.
    /// </para>
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1054:URI-like parameters should not be strings")]
    public void SetInitialTemplate(string name, string? namespaceUri = null)
    {
        _initialTemplate = name;
        _initialTemplateNamespace = namespaceUri;
    }

    /// <summary>
    /// Sets the initial mode, determining which set of templates is applied to the source document.
    /// </summary>
    /// <param name="mode">
    /// The mode name. Use <c>"#unnamed"</c> to explicitly select the unnamed (default) mode,
    /// or a specific mode name to select templates declared with that <c>mode</c> attribute.
    /// </param>
    /// <param name="namespaceUri">
    /// The namespace URI of the mode, or <c>null</c> for modes in no namespace.
    /// </param>
    /// <remarks>
    /// <para>
    /// Modes allow a stylesheet to define multiple sets of template rules for the same
    /// input nodes. For example, a stylesheet might have a <c>"toc"</c> mode for generating
    /// a table of contents and a default mode for the main output.
    /// </para>
    /// <para>
    /// If no initial mode is set, the unnamed (default) mode is used. The stylesheet's
    /// <c>xsl:stylesheet/@default-mode</c> attribute can also influence this behavior.
    /// </para>
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1054:URI-like parameters should not be strings")]
    public void SetInitialMode(string mode, string? namespaceUri = null)
    {
        _initialMode = mode;
        _initialModeNamespace = namespaceUri;
    }

    /// <summary>
    /// Sets the initial function to call, using the XSLT 3.0 "call function" invocation style.
    /// </summary>
    /// <param name="name">
    /// The function name. Must match a public <c>xsl:function</c> declared with
    /// <c>visibility="public"</c> (or the default visibility in XSLT 3.0).
    /// </param>
    /// <param name="namespaceUri">
    /// The namespace URI of the function. Stylesheet functions must be in a non-null namespace.
    /// </param>
    /// <remarks>
    /// <para>
    /// When using call-function invocation, supply arguments via
    /// <see cref="AddInitialFunctionArgument"/> in the order declared by the function's
    /// <c>xsl:param</c> elements. No source document is required — pass <c>null</c> to
    /// <see cref="TransformAsync(string?, CancellationToken)"/>.
    /// </para>
    /// </remarks>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1054:URI-like parameters should not be strings")]
    public void SetInitialFunction(string name, string? namespaceUri = null)
    {
        _initialFunction = name;
        _initialFunctionNamespace = namespaceUri;
    }

    /// <summary>
    /// Adds a positional argument for the initial function call.
    /// </summary>
    /// <param name="value">
    /// The argument value. Arguments are positional — add them in the same order as the
    /// <c>xsl:param</c> declarations in the target <c>xsl:function</c>.
    /// </param>
    /// <remarks>
    /// Only used with call-function invocation (see <see cref="SetInitialFunction"/>).
    /// Call this method once per function parameter, in declaration order.
    /// </remarks>
    public void AddInitialFunctionArgument(object? value)
    {
        _initialFunctionArgs.Add(value);
    }

    /// <summary>
    /// Sets the URI of the source document, used for <c>base-uri()</c> and
    /// <c>document-uri()</c> resolution during transformation.
    /// </summary>
    /// <param name="uri">
    /// The URI to associate with the source document. This does not load the document
    /// from the URI — it only sets the base URI metadata on the document node created
    /// from the <c>inputXml</c> string passed to <see cref="TransformAsync(string?, CancellationToken)"/>.
    /// </param>
    /// <remarks>
    /// Setting a source document URI is important when the stylesheet uses relative URIs
    /// in <c>doc()</c> or <c>document()</c> calls that should resolve relative to the
    /// source document's location rather than the stylesheet's base URI.
    /// </remarks>
    public void SetSourceDocumentUri(Uri uri)
    {
        _sourceDocumentUri = uri;
    }

    /// <summary>
    /// Sets the base output URI — where the principal result will be written (XSLT 3.0 §2.3).
    /// </summary>
    /// <param name="uri">Absolute URI of the principal output destination.</param>
    /// <remarks>
    /// This is what <c>fn:current-output-uri()</c> reports while the principal result is being
    /// produced, and what a relative <c>xsl:result-document/@href</c> resolves against. Leave it
    /// unset when the result has no URI — writing to stdout or to a string — in which case
    /// <c>current-output-uri()</c> correctly returns the empty sequence.
    /// </remarks>
    public void SetBaseOutputUri(Uri uri)
    {
        _baseOutputUri = uri;
    }

    /// <summary>
    /// Enables XInclude 1.0 expansion of the principal source document. When on, any
    /// <c>xi:include</c> (<c>parse="xml"</c>) elements in the input passed to
    /// <see cref="TransformAsync(string?, CancellationToken)"/> are expanded before the
    /// document is transformed. Off by default.
    /// </summary>
    /// <param name="allowRemote">
    /// When <see langword="true"/>, remote (<c>http:</c>/<c>https:</c>) include targets may be
    /// fetched. Defaults to <see langword="false"/> (only <c>file:</c>/relative targets resolve).
    /// </param>
    /// <param name="resolver">
    /// Optional host resolver for include targets; when <see langword="null"/> a built-in
    /// local-file resolver honoring <paramref name="allowRemote"/> is used.
    /// </param>
    /// <remarks>
    /// A source base URI is required so relative <c>href</c>s resolve — set it via
    /// <see cref="SetSourceDocumentUri(Uri)"/> before transforming.
    /// </remarks>
    public void EnableXInclude(bool allowRemote = false,
        PhoenixmlDb.Core.Xml.IXmlResourceResolver? resolver = null)
    {
        _expandXInclude = true;
        _allowRemoteXInclude = allowRemote;
        _xIncludeResolver = resolver;
    }

    /// <summary>
    /// Sets an XPath expression to select the initial context node from the source document.
    /// </summary>
    /// <param name="select">
    /// An XPath expression evaluated against the source document. The result becomes the
    /// initial context item for the transformation. For example, <c>"/doc"</c> selects the
    /// document element named <c>doc</c> instead of the document root node.
    /// </param>
    /// <remarks>
    /// By default, the initial context item is the document node (root) of the source document.
    /// Use this method when the stylesheet expects a specific element or node as its starting
    /// context rather than the root.
    /// </remarks>
    public void SetSourceSelect(string select)
    {
        _sourceSelect = select;
    }

    /// <summary>
    /// Sets an XPath expression to determine the initial match selection for the initial mode.
    /// </summary>
    /// <param name="select">
    /// An XPath expression evaluated with the source document as context. Templates from the
    /// initial mode are applied to each item in the resulting sequence, rather than to the
    /// document root.
    /// </param>
    /// <remarks>
    /// <para>
    /// This corresponds to the XSLT 3.0 <c>initial-match-selection</c> concept. It allows
    /// you to apply templates to a computed set of nodes rather than the single root node.
    /// For example, <c>"//chapter"</c> would apply templates to every <c>chapter</c> element
    /// in the source document.
    /// </para>
    /// </remarks>
    public void SetInitialModeSelect(string select)
    {
        _initialModeSelect = select;
    }

    /// <summary>
    /// fn:transform's <c>initial-match-selection</c>: the items templates are applied to, as values
    /// (they may be nodes of the caller's store, or atomic values). Takes precedence over
    /// <see cref="SetInitialModeSelect"/>.
    /// </summary>
    internal void SetInitialModeSelectValue(object? items) => _initialModeSelectValue = items;

    /// <summary>
    /// Registers a named collection of document file paths, making them available to the
    /// XPath <c>fn:collection()</c> function during transformation.
    /// </summary>
    /// <param name="uri">
    /// The collection URI that the stylesheet passes to <c>fn:collection()</c>.
    /// Use an empty string for the default collection (called with no arguments).
    /// </param>
    /// <param name="documentPaths">
    /// File system paths to XML documents that comprise the collection.
    /// </param>
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1054")]
    public void SetCollection(string uri, List<string> documentPaths)
    {
        _collections[uri] = documentPaths;
    }

    /// <summary>
    /// Sets a trace listener for debugging template matching, function calls, and
    /// built-in rule invocations during transformation.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The callback receives three arguments:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <b>depth</b> (<see cref="int"/>) — the call-stack depth, useful for indenting trace output.
    /// </description></item>
    /// <item><description>
    /// <b>eventType</b> (<see cref="string"/>) — the kind of event, e.g. <c>"template-match"</c>,
    /// <c>"function-call"</c>, or <c>"built-in-rule"</c>.
    /// </description></item>
    /// <item><description>
    /// <b>details</b> (<see cref="string"/>) — a human-readable description of the event,
    /// including the matched pattern, function name, or rule information.
    /// </description></item>
    /// </list>
    /// <example>
    /// <code>
    /// transformer.TraceListener = (depth, eventType, details) =>
    ///     Console.WriteLine($"{new string(' ', depth * 2)}[{eventType}] {details}");
    /// </code>
    /// </example>
    /// </remarks>
    public Action<int, string, string>? TraceListener { get; set; }

    /// <summary>
    /// Listener for <c>xsl:message</c> output. Receives the message text and a boolean
    /// indicating whether <c>terminate="yes"</c> was specified.
    /// When not set, messages are silently discarded.
    /// </summary>
    public Action<string, bool>? MessageListener { get; set; }

    /// <summary>
    /// Receives processor warnings: the xsl:mode warning-on-no-match diagnostic, reported once per
    /// node processed with no matching template rule; warning-on-multiple-match; and, with
    /// <see cref="StreamingFallbackWarnings"/>, why the input was read into memory.
    /// </summary>
    public Action<string>? WarningListener { get; set; }

    /// <summary>
    /// Extended listener for <c>xsl:message</c> that also receives source location (line, column).
    /// Takes precedence over <see cref="MessageListener"/> when set.
    /// </summary>
    public Action<string, bool, int, int>? MessageListenerWithLocation { get; set; }

    /// <summary>
    /// Transforms an XML string using the loaded stylesheet and returns the serialized
    /// primary result document.
    /// </summary>
    /// <param name="inputXml">
    /// The source XML document to transform, or <c>null</c> when using call-template
    /// or call-function invocation that does not require a source document.
    /// When <c>null</c>, an empty placeholder document is used internally.
    /// </param>
    /// <param name="ct">
    /// Cancellation token for aborting long-running transformations. When cancelled,
    /// an <see cref="OperationCanceledException"/> is thrown.
    /// </param>
    /// <returns>
    /// The serialized primary result document as a string. The serialization format
    /// (XML, HTML, text, JSON, or adaptive) is determined by the stylesheet's
    /// <c>xsl:output</c> declaration.
    /// </returns>
    /// <exception cref="InvalidOperationException">
    /// No stylesheet has been loaded. Call <see cref="LoadStylesheetAsync"/> first.
    /// </exception>
    /// <exception cref="XsltException">
    /// A runtime error occurred during transformation, such as a type error,
    /// missing template, or evaluation failure.
    /// </exception>
    /// <exception cref="OperationCanceledException">
    /// The <paramref name="ct"/> cancellation token was triggered.
    /// </exception>
    /// <remarks>
    /// <para>
    /// After this method returns, any secondary outputs produced by
    /// <c>xsl:result-document</c> instructions are available in
    /// <see cref="SecondaryResultDocuments"/>.
    /// </para>
    /// <para>
    /// The transformation runs on a dedicated thread with a 256 MB stack, so deep recursion does
    /// not overflow the caller's stack. The calling thread is not held while it runs: the returned
    /// task completes when the transformation does. After the transformation first awaits real
    /// I/O (an HTTP document, for instance), the rest of it runs on the thread pool. On
    /// browser-wasm, which cannot start threads, it runs inline on the caller's stack.
    /// </para>
    /// <para>
    /// <b>Which thread your code resumes on.</b> Because the work happens on another thread, the
    /// task completes there, and code after <c>await</c> resumes wherever the awaiter sends it:
    /// on the captured <see cref="System.Threading.SynchronizationContext"/> when there is one
    /// (WinForms, WPF, MAUI with their context installed), otherwise on a thread-pool thread.
    /// A host that calls from a UI thread WITHOUT a synchronization context — a plugin invoked
    /// from a native message loop, say — is therefore on a pool thread after the await and must
    /// marshal UI work (dialogs, editor calls) back to the UI thread itself.
    /// </para>
    /// <para>
    /// <b>A busy thread pool.</b> Completing the task also takes a thread-pool thread, so in a
    /// host whose pool is saturated a finished transformation waits for one before the caller sees
    /// its result. A host that cannot rely on a free pool thread can call
    /// <see cref="Transform(string?, CancellationToken)"/> on a thread of its own: the result comes
    /// back on that thread, without the pool.
    /// </para>
    /// </remarks>
    public async Task<string> TransformAsync(string? inputXml, CancellationToken ct = default)
    {
        if (_compiled == null)
            throw new InvalidOperationException("No stylesheet loaded. Call LoadStylesheetAsync first.");

        var options = BuildTransformOptions(hasSource: inputXml != null, rawBox: null, ct: ct);

        var engine = new XsltTransformEngine(_compiled.Stylesheet, _compiled.TemplateIndex, SchemaProvider);
        // No input — use empty document
        string result;
        try
        {
            result = await engine.TransformAsync(inputXml ?? "<empty/>", options).ConfigureAwait(false);
        }
        finally
        {
            LastTransformStreamed = engine.StreamedPrincipalInput;
            LastResultMarkup = engine.ResultMarkup;
        }

        // If a handler is set, write secondary results to the provided writers
        await PublishSecondaryResultsAsync(engine, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Transforms <paramref name="inputXml"/> and returns the RAW XDM value of the
    /// transformation — the typed result (xs:boolean, xs:integer, map, array, node, …)
    /// preserved end-to-end, not serialized to a string and reparsed.
    ///
    /// Used by <c>fn:transform()</c> with <c>delivery-format='raw'</c> from XQuery,
    /// where the caller wants to consume the typed result directly rather than as
    /// XML markup.
    /// </summary>
    /// <returns>
    /// The raw XDM value: a single item, an <c>object?[]</c> for sequences, or
    /// <c>null</c> for the empty sequence.
    /// <para>
    /// A transformation whose result was CONSTRUCTED rather than returned — a literal result
    /// element, <c>xsl:element</c>, most stylesheets — has no typed value to hand back, because
    /// those nodes are written to the output buffer and never reach the sequence collector. For
    /// that case this returns the serialized markup as a <see cref="string"/> and the caller
    /// re-parses it, which is the same tiering
    /// <c>XsltTransformEngine.TransformRawAsync</c> uses.
    /// </para>
    /// <para>
    /// This used to be documented as honoured only for <see cref="SetInitialFunction"/>
    /// invocations, and it returned <c>null</c> for everything else — silently, so
    /// <c>fn:transform</c> from a query produced an empty <c>?output</c> and exit code 0 for
    /// every node-constructing stylesheet (Martin Honnen xslt#173). The limitation was real, but
    /// describing it in the contract is not the same as it being correct.
    /// </para>
    /// </returns>
    public async Task<object?> TransformToValueAsync(string? inputXml, CancellationToken ct = default)
    {
        var value = await TransformToValueOrMarkupAsync(inputXml, ct).ConfigureAwait(false);
        // A node of the run comes back wrapped; the caller gets it as a node of a store of its own.
        return value is XsltTransformEngine.SerializedMarkup markup ? markup.Text
            : XsltTransformProvider.ReanchorCrossStoreResult(value, outerBuilder: null);
    }

    /// <summary>
    /// <see cref="TransformToValueAsync"/>, with a constructed result tree marked as
    /// <see cref="XsltTransformEngine.SerializedMarkup"/> so fn:transform can tell it from a
    /// typed xs:string result.
    /// </summary>
    internal async Task<object?> TransformToValueOrMarkupAsync(string? inputXml, CancellationToken ct = default)
    {
        if (_compiled == null)
            throw new InvalidOperationException("No stylesheet loaded. Call LoadStylesheetAsync first.");

        var rawBox = new RawResultBox();
        var options = BuildTransformOptions(hasSource: inputXml != null, rawBox: rawBox, ct: ct);

        var engine = new XsltTransformEngine(_compiled.Stylesheet, _compiled.TemplateIndex, SchemaProvider);
        string serialized;
        try
        {
            serialized = await engine.TransformAsync(inputXml ?? "<empty/>", options).ConfigureAwait(false);
        }
        finally
        {
            LastTransformStreamed = engine.StreamedPrincipalInput;
        }

        SecondaryResultDocuments = engine.SecondaryResultDocuments;
        PrincipalResultTree = engine.PrincipalResultTree;
        if (rawBox.Value != null)
            return rawBox.Value;

        // Nothing was boxed, so fall back to the serialized buffer — which this method used to
        // discard outright, returning null.
        //
        // A template whose body CONSTRUCTS nodes (a literal result element, xsl:element, …)
        // writes them to the output buffer rather than to the sequence collector, so there is
        // no typed value to box and never was one. Returning null for that case meant
        // fn:transform with delivery-format='raw' from a query yielded an empty ?output and
        // exit code 0 — silently, for every node-constructing stylesheet, which is most of
        // them (Martin Honnen xslt#173).
        //
        // Returning the markup as a string is the contract XsltTransformEngine.TransformRawAsync
        // already uses for this tier; the caller re-parses it into its own store. This method
        // had only the typed tier, which is why the stylesheet-side path handled constructed
        // nodes and the query-side path did not.
        return !string.IsNullOrEmpty(serialized) ? new XsltTransformEngine.SerializedMarkup(serialized) : null;
    }

    /// <summary>
    /// The value of the transformation by the engine's raw route, as the stylesheet side of
    /// fn:transform reads it: the items as the stylesheet returned them, nodes wrapped for the
    /// caller's store (a node of a tree the run was given is the caller's own node), or the
    /// serialized result tree as <see cref="XsltTransformEngine.SerializedMarkup"/>. The value route
    /// above returns the typed items only for the JSON and adaptive output methods, so a node the
    /// stylesheet returned reached the caller as markup, parsed again.
    /// </summary>
    internal async Task<object?> TransformRawValueAsync(string? inputXml, CancellationToken ct = default)
    {
        if (_compiled == null)
            throw new InvalidOperationException("No stylesheet loaded. Call LoadStylesheetAsync first.");

        // The box takes a typed initial-function result, as on the sequence route below.
        var rawBox = new RawResultBox();
        var options = BuildTransformOptions(hasSource: inputXml != null, rawBox: rawBox, ct: ct);
        var engine = new XsltTransformEngine(_compiled.Stylesheet, _compiled.TemplateIndex, SchemaProvider);
        object? raw;
        try
        {
            raw = await engine.TransformRawAsync(inputXml ?? "<empty/>", options).ConfigureAwait(false);
        }
        finally
        {
            LastTransformStreamed = engine.StreamedPrincipalInput;
        }
        SecondaryResultDocuments = engine.SecondaryResultDocuments;
        PrincipalResultTree = engine.PrincipalResultTree;
        return rawBox.Value ?? raw;
    }

    /// <summary>
    /// Transforms an <see cref="Xdm.XdmSequence"/> source — pass the typed result of one
    /// transformation directly into another, without serializing through XML markup.
    /// The engine reads the sequence's backing <c>Store</c> to navigate any node items.
    /// </summary>
    /// <remarks>
    /// <para>
    /// When <paramref name="source"/> is null or empty, the transformation runs without
    /// a principal source document — appropriate for <c>xsl:initial-template</c> /
    /// <c>xsl:initial-function</c> invocation. Otherwise the first node item in the
    /// sequence becomes the principal source.
    /// </para>
    /// <para>
    /// If the sequence contains node items, its <see cref="Xdm.XdmSequence.Store"/> must
    /// be a compatible <see cref="XdmInMemoryStore"/> — typically a sequence produced
    /// by a previous call to <see cref="TransformToSequenceAsync(Xdm.XdmSequence?, CancellationToken)"/>.
    /// </para>
    /// </remarks>
    public async Task<string> TransformAsync(Xdm.XdmSequence? source, CancellationToken ct = default)
    {
        if (_compiled == null)
            throw new InvalidOperationException("No stylesheet loaded. Call LoadStylesheetAsync first.");

        var (sourceNode, sourceStore) = ExtractSourceFromSequence(source);
        // Mirror TransformToSequenceAsync's non-node-head handling. When the
        // sequence's head item isn't a node (typical JSON-chained workflow where
        // the previous transform yielded a map / array via parse-json), feed it
        // as the *initial context item* instead of substituting <empty/>.
        // Without this the map/array is discarded and the next stylesheet's
        // match="." template sees the placeholder document — lookups on a
        // document trip "Lookup requires a map or array, got XdmDocument".
        // (Martin Honnen JSON-chaining repro 2026-05-23.)
        var (nonNodeHead, nonNodeStore) = sourceNode == null
            ? ExtractNonNodeHeadFromSequence(source)
            : (null, null);
        var store = sourceStore ?? nonNodeStore ?? new XdmInMemoryStore();
        var options = BuildTransformOptions(
            hasSource: sourceNode != null || nonNodeHead != null,
            rawBox: null, ct: ct);

        var engine = new XsltTransformEngine(_compiled.Stylesheet, _compiled.TemplateIndex, SchemaProvider);
        string result;
        if (sourceNode != null)
        {
            result = await engine.TransformAsync(sourceNode, options, store).ConfigureAwait(false);
        }
        else if (nonNodeHead != null)
        {
            // TransformRawWithInitialContextItemAsync threads the head as the
            // initial focus and runs the templates. For stylesheets whose
            // templates produce serialized output via literal result elements
            // (Martin's scenario), it returns the outputBuilder text as a
            // string. For stylesheets that produce typed sequences intended for
            // chaining (maps, arrays, atomic values), use
            // TransformToSequenceAsync instead — TransformAsync's string return
            // type can only faithfully represent serialized output.
            var raw = await engine.TransformRawWithInitialContextItemAsync(nonNodeHead, options, store).ConfigureAwait(false);
            result = raw switch
            {
                null => string.Empty,
                XsltTransformEngine.SerializedMarkup markup => markup.Text,
                string s => s,
                _ => raw.ToString() ?? string.Empty
            };
        }
        else
        {
            result = await engine.TransformAsync("<empty/>", options).ConfigureAwait(false);
        }

        await PublishSecondaryResultsAsync(engine, ct).ConfigureAwait(false);
        return result;
    }

    /// <summary>
    /// Transforms an <see cref="Xdm.XdmSequence"/> and returns the raw XDM result wrapped
    /// in another <see cref="Xdm.XdmSequence"/> that carries the engine's node-store, so
    /// the result can be passed directly to another <see cref="TransformAsync(Xdm.XdmSequence?, CancellationToken)"/>
    /// or XQuery call without serialization.
    /// </summary>
    public async Task<Xdm.XdmSequence> TransformToSequenceAsync(Xdm.XdmSequence? source, CancellationToken ct = default)
    {
        if (_compiled == null)
            throw new InvalidOperationException("No stylesheet loaded. Call LoadStylesheetAsync first.");

        var (sourceNode, sourceStore) = ExtractSourceFromSequence(source);
        // When the sequence's head item isn't a node (typical for JSON-chained
        // workflows where the previous transform yielded a map / array via
        // parse-json), feed it to the engine as the *initial context item*
        // instead of substituting an <empty/> placeholder. Without this the
        // map gets discarded and the next stylesheet's `match="."` template
        // sees the placeholder document — lookups on a document trip
        // "Lookup requires a map or array, got XdmDocument".
        var (nonNodeHead, nonNodeStore) = sourceNode == null
            ? ExtractNonNodeHeadFromSequence(source)
            : (null, null);
        // Use the source's store so result nodes share it; fall back to a fresh one
        // when the source has no nodes (engine will populate it during execution).
        var resultStore = sourceStore ?? nonNodeStore ?? new XdmInMemoryStore();

        // Set ReturnRawXdm + RawResult so the initial-function path stores its typed
        // result in the box (otherwise SerializeFunctionResult atomizes it to a string).
        // The initial-template / initial-mode / default paths use TransformRawAsync's
        // own sequence-collection path, which already preserves typed values.
        var rawBox = new RawResultBox();
        var options = BuildTransformOptions(
            hasSource: sourceNode != null || nonNodeHead != null,
            rawBox: rawBox, ct: ct);

        var engine = new XsltTransformEngine(_compiled.Stylesheet, _compiled.TemplateIndex, SchemaProvider);
        // Use TransformRawAsync, which sets up sequence collection across ALL invocation
        // paths (initial-function, initial-template, initial-mode, default apply-templates)
        // and returns the typed result. The plain TransformAsync path only captures
        // initial-function results into RawResult, leaving template/mode invocations
        // stuck on the text-serializer path.
        object? raw;
        if (sourceNode != null)
            raw = await engine.TransformRawAsync(sourceNode, options, resultStore).ConfigureAwait(false);
        else if (nonNodeHead != null)
            raw = await engine.TransformRawWithInitialContextItemAsync(nonNodeHead, options, resultStore).ConfigureAwait(false);
        else
            raw = await engine.TransformRawAsync("<empty/>", options).ConfigureAwait(false);

        SecondaryResultDocuments = engine.SecondaryResultDocuments;
        PrincipalResultTree = engine.PrincipalResultTree;

        // Prefer the explicit RawResult box (initial-function path) when set; otherwise
        // use TransformRawAsync's return value (template / mode / default paths).
        // The run's nodes come back wrapped (they leave its store); the caller gets them as nodes of
        // the result store, never the wrapper.
        var typedResult = XsltTransformProvider.ReanchorCrossStoreResult(rawBox.Value ?? raw, resultStore);

        // Initial-template / initial-mode / default paths whose templates use plain LRE
        // (no <xsl:document> wrapper, no xsl:output method=adaptive/json) come back as a
        // serialized XML string. For the chaining use case the caller wants a navigable
        // node — re-parse the markup into a fresh XdmDocument backed by `resultStore` so
        // downstream TransformAsync(XdmSequence) calls can navigate it.
        // Only that serialized markup is parsed: a typed xs:string result is the value as it
        // stands, whatever characters it holds.
        if (typedResult is XsltTransformEngine.SerializedMarkup markup)
        {
            typedResult = LooksLikeXml(markup.Text)
                ? TryParseToXdmDocument(markup.Text, resultStore) ?? (object)markup.Text
                : markup.Text;
        }

        // Normalize raw value into an item list. Single item → 1-item sequence;
        // object?[] → as-is; null → empty sequence.
        return typedResult switch
        {
            null => Xdm.XdmSequence.Empty,
            object?[] arr => Xdm.XdmSequence.FromEngineResult(arr, resultStore),
            _ => Xdm.XdmSequence.FromEngineResult(new[] { typedResult }, resultStore),
        };
    }

    /// <summary>Heuristic: the result starts with a tag, suggesting XML markup.</summary>
    private static bool LooksLikeXml(string s)
    {
        var i = 0;
        while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
        return i < s.Length && s[i] == '<';
    }

    /// <summary>
    /// Parses serialized XML markup into an <see cref="Xdm.Nodes.XdmDocument"/> registered
    /// with <paramref name="store"/>. Returns null if parsing fails (the caller falls back
    /// to keeping the raw string).
    /// </summary>
    private static Xdm.Nodes.XdmDocument? TryParseToXdmDocument(string xml, XdmInMemoryStore store)
    {
        try
        {
            var doc = new System.Xml.XmlDocument { PreserveWhitespace = true };
            try
            {
                doc.LoadXml(xml);
                return Engine.XsltTransformEngine.ConvertToXdm(doc, store);
            }
            catch (System.Xml.XmlException)
            {
                // A sequence constructor can produce a fragment rather than one document
                // element. Preserve the historical first-child behavior without serializing
                // and reparsing that child.
            doc.LoadXml($"<_root_>{xml}</_root_>");
            var firstChild = doc.DocumentElement?.FirstChild;
                return firstChild == null
                    ? null
                    : Engine.XsltTransformEngine.ConvertNodeToXdm(firstChild, store);
            }
        }
        catch (System.Xml.XmlException)
        {
            return null;
        }
    }

    /// <summary>
    /// Pulls the first node item out of a sequence (to use as principal source) and
    /// the store backing the sequence's node items. Returns (null, null) for null
    /// or empty input — the transformation will run source-less.
    /// </summary>
    private static (Xdm.Nodes.XdmNode? node, XdmInMemoryStore? store) ExtractSourceFromSequence(Xdm.XdmSequence? source)
    {
        if (source is null || source.IsEmpty)
            return (null, null);

        Xdm.Nodes.XdmNode? firstNode = null;
        for (var i = 0; i < source.Count; i++)
        {
            if (source[i] is Xdm.Nodes.XdmNode n)
            {
                firstNode = n;
                break;
            }
        }
        if (firstNode == null)
            return (null, null);

        if (source.Store is XdmInMemoryStore store)
            return (firstNode, store);

        // Sequence carries node items but the store is missing or of an incompatible
        // type. The engine needs the matching store to navigate the node's children.
        throw new InvalidOperationException(
            "XdmSequence contains node items but Store is null or not an XdmInMemoryStore. " +
            "Construct the sequence via XsltTransformer.TransformToSequenceAsync (which carries " +
            "the engine's store) or via XdmSequence.OfNode(node, store) with a matching store.");
    }

    /// <summary>
    /// Returns the head item of <paramref name="source"/> when it isn't an
    /// <see cref="Xdm.Nodes.XdmNode"/> — typically a map, array, atomic value or
    /// function-item produced by a previous transform's <c>parse-json</c> /
    /// <c>map:*</c> / <c>array:*</c> call. The caller routes node items through
    /// <see cref="ExtractSourceFromSequence(Xdm.XdmSequence?)"/> instead.
    /// </summary>
    private static (object? item, XdmInMemoryStore? store) ExtractNonNodeHeadFromSequence(Xdm.XdmSequence? source)
    {
        if (source is null || source.IsEmpty) return (null, null);
        var head = source[0];
        if (head is Xdm.Nodes.XdmNode) return (null, null);
        return (head, source.Store as XdmInMemoryStore);
    }

    /// <summary>
    /// Builds the <see cref="XsltTransformOptions"/> from the transformer's current
    /// configuration (parameters, initial-template / mode / function selection, listeners,
    /// resource policy, preloaded resources). Centralized so the four <c>TransformAsync</c>
    /// / <c>TransformToValueAsync</c> overloads stay in sync as new options are added.
    /// </summary>
    private XsltTransformOptions BuildTransformOptions(bool hasSource, RawResultBox? rawBox, CancellationToken ct)
    {
        // Every transformation builds its options here first, so this resets the flag for each.
        LastTransformStreamed = false;
        var paramDict = new Dictionary<QName, object?>();
        foreach (var (name, value) in _typedParameters)
            paramDict[new QName(NamespaceId.None, name)] = value;
        // Applied second so an explicitly-qualified name wins over a same-local-name string one.
        foreach (var (name, value) in _typedParametersByQName)
            paramDict[name] = value;

        return new XsltTransformOptions
        {
            InitialTemplate = _initialTemplate != null
                ? ResolveQName(_initialTemplate, _initialTemplateNamespace)
                : null,
            InitialMode = _initialMode != null
                ? (_initialMode is "#default"
                    // "#default" selects the package/stylesheet default mode. When
                    // @default-mode names a mode, THAT (possibly private) named mode is the
                    // initial mode — and it is eligible precisely because it is the default
                    // mode (XSLT 3.0 §5.7.1, W3C package-001p/q/r, package-012). Falls back to
                    // the unnamed mode (empty QName) when no @default-mode is declared.
                    ? (Stylesheet?.DefaultMode ?? new QName(NamespaceId.None, ""))
                    : _initialMode is "#unnamed"
                        // "#unnamed" always selects the unnamed mode (empty QName), never a
                        // mode literally named "#unnamed" and never the named default mode.
                        ? new QName(NamespaceId.None, "")
                        : ResolveQName(_initialMode, _initialModeNamespace))
                : null,
            InitialFunction = _initialFunction != null
                ? ResolveQName(_initialFunction, _initialFunctionNamespace)
                : null,
            InitialFunctionArguments = _initialFunctionArgs,
            InitialParameters = paramDict,
            InitialTemplateParameters = _initialTemplateParams,
            InitialTunnelParameters = _initialTunnelParams,
            CancellationToken = ct,
            SourceDocumentUri = _sourceDocumentUri,
            BaseOutputUri = _baseOutputUri,
            ExpandXInclude = _expandXInclude,
            DisableStreaming = DisableStreaming,
            GlobalContextItem = _globalContextItem,
            ImplicitTimezone = ImplicitTimezone,
            SourceValidation = SourceValidation,
            DocumentValidation = DocumentValidation,
            StrictStreamability = StrictStreamability,
            StreamingFallback = StreamingFallback,
            StreamingFallbackWarnings = StreamingFallbackWarnings,
            ReadWholeUnderStrictStreamability = ReadWholeUnderStrictStreamability,
            AllowRemoteXInclude = _allowRemoteXInclude,
            XIncludeResolver = _xIncludeResolver,
            HasSourceDocument = hasSource,
            SourceSelect = _sourceSelect,
            InitialModeSelect = _initialModeSelect,
            InitialModeSelectValue = _initialModeSelectValue,
            Collections = _collections.Count > 0 ? _collections : null,
            TraceListener = TraceListener,
            MessageListener = MessageListener,
            MessageListenerWithLocation = MessageListenerWithLocation,
            WarningListener = WarningListener,
            ResourcePolicy = ResourcePolicy,
            AllowedOutputMethods = AllowedOutputMethods,
            RegexMatchTimeout = RegexMatchTimeout,
            MaxStringLength = MaxStringLength,
            MaxRecursionDepth = MaxRecursionDepth,
            KeepResultMarkup = KeepResultMarkup,
            PreloadedResources = PreloadedResources,
            XQueryModules = XQueryModules?.ToDictionary(kv => kv.Key, kv => kv.Value.ToList(), StringComparer.Ordinal),
            ReturnRawXdm = rawBox != null,
            RawResult = rawBox ?? new RawResultBox(),
        };
    }

    // ── Synchronous entry points (xslt#309) ─────────────────────────────────────────────────
    // The async methods complete off the calling thread, so code after `await` resumes on the
    // synchronization context or the thread pool. A host that must stay on its own thread — a
    // desktop plugin on a UI thread with no context, a server that isolates work on dedicated
    // threads — calls these instead. The work still runs on the engine's large-stack thread, for
    // recursion depth; the calling thread waits for it and gets the result back itself.

    internal static T OnCallersThread<T>(Func<Task<T>> work)
    {
        // Blocking is how these keep the caller on its thread, and the browser cannot block.
        if (OperatingSystem.IsBrowser())
            throw new PlatformNotSupportedException(
                "The synchronous overloads block the calling thread, which browser WebAssembly does not allow. Use the Async methods.");
        return LargeStack.RunSynchronously(work);
    }

    /// <summary>
    /// Loads and compiles a stylesheet, returning on the calling thread. The synchronous form of
    /// <see cref="LoadStylesheetAsync"/>; see it for the parameters and errors.
    /// </summary>
    /// <remarks>
    /// The calling thread is blocked until the stylesheet is loaded and does not change: use this
    /// from a UI thread that has no <see cref="System.Threading.SynchronizationContext"/>, where
    /// <c>await LoadStylesheetAsync(...)</c> would resume on a thread-pool thread. Not available
    /// on browser WebAssembly, which cannot block.
    /// </remarks>
    /// <exception cref="PlatformNotSupportedException">Called on browser WebAssembly.</exception>
    public void LoadStylesheet(string stylesheetXml, Uri? baseUri = null,
        Dictionary<string, string>? staticParams = null,
        Dictionary<string, List<(string? Version, string FilePath)>>? packageCatalog = null,
        PackageVersionResolution packageVersionResolution = PackageVersionResolution.Highest)
        => OnCallersThread(async () =>
        {
            await LoadStylesheetAsync(stylesheetXml, baseUri, staticParams, packageCatalog, packageVersionResolution).ConfigureAwait(false);
            return true;
        });

    /// <summary>
    /// Transforms <paramref name="inputXml"/> and returns the serialized result on the calling
    /// thread. The synchronous form of <see cref="TransformAsync(string?, CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// The calling thread is blocked until the transformation finishes and does not change; the
    /// transformation itself runs on the engine's large-stack thread, so deep recursion is as safe
    /// as with the async method. Nothing is queued to the thread pool unless the transformation
    /// performs real I/O. Not available on browser WebAssembly.
    /// </remarks>
    /// <exception cref="PlatformNotSupportedException">Called on browser WebAssembly.</exception>
    public string Transform(string? inputXml, CancellationToken ct = default)
        => OnCallersThread(() => TransformAsync(inputXml, ct));

    /// <summary>
    /// Transforms <paramref name="inputXml"/> and returns the raw result value on the calling
    /// thread. The synchronous form of <see cref="TransformToValueAsync"/>.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">Called on browser WebAssembly.</exception>
    public object? TransformToValue(string? inputXml, CancellationToken ct = default)
        => OnCallersThread(() => TransformToValueAsync(inputXml, ct));

    /// <summary>
    /// Transforms an XDM sequence and returns the serialized result on the calling thread. The
    /// synchronous form of <see cref="TransformAsync(Xdm.XdmSequence?, CancellationToken)"/>.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">Called on browser WebAssembly.</exception>
    public string Transform(Xdm.XdmSequence? source, CancellationToken ct = default)
        => OnCallersThread(() => TransformAsync(source, ct));

    /// <summary>
    /// Transforms an XDM sequence and returns the result sequence on the calling thread. The
    /// synchronous form of <see cref="TransformToSequenceAsync"/>.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">Called on browser WebAssembly.</exception>
    public Xdm.XdmSequence TransformToSequence(Xdm.XdmSequence? source, CancellationToken ct = default)
        => OnCallersThread(() => TransformToSequenceAsync(source, ct));

    /// <summary>
    /// Transforms XML read from <paramref name="inputXml"/> and writes the result to
    /// <paramref name="output"/>, returning on the calling thread. The synchronous form of
    /// <see cref="TransformAsync(TextReader, TextWriter, CancellationToken)"/>.
    /// </summary>
    /// <exception cref="PlatformNotSupportedException">Called on browser WebAssembly.</exception>
    public void Transform(TextReader inputXml, TextWriter output, CancellationToken ct = default)
        => OnCallersThread(async () =>
        {
            await TransformAsync(inputXml, output, ct).ConfigureAwait(false);
            return true;
        });

    /// <summary>
    /// Transforms XML from a <see cref="TextReader"/> source. When the initial mode is
    /// streamable the input is streamed from the reader, as by the <see cref="Stream"/>
    /// overloads; otherwise it is read whole and transformed in memory.
    /// </summary>
    public async Task<string> TransformAsync(TextReader inputXml, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputXml);
        if (WillStreamFromReader())
        {
            using var result = new StringWriter(System.Globalization.CultureInfo.InvariantCulture);
            await StreamTransformAsync(inputXml, result, ct).ConfigureAwait(false);
            return result.ToString();
        }
        var xml = await inputXml.ReadToEndAsync(ct).ConfigureAwait(false);
        return await TransformAsync(xml, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Transforms XML from a <see cref="Stream"/> source.
    /// </summary>
    public async Task<string> TransformAsync(Stream inputXml, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputXml);
        using var reader = new StreamReader(inputXml, leaveOpen: true);
        return await TransformAsync(reader, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Transforms XML and writes the primary result to a <see cref="TextWriter"/>.
    /// </summary>
    public async Task TransformAsync(string? inputXml, TextWriter output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(output);
        var result = await TransformAsync(inputXml, ct).ConfigureAwait(false);
        await output.WriteAsync(result.AsMemory(), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Transforms XML from a <see cref="TextReader"/> and writes to a <see cref="TextWriter"/>.
    /// When the initial mode is streamable the input is streamed from the reader and the result
    /// written as it is produced, as by the <see cref="Stream"/> overloads; otherwise the input
    /// is read whole and transformed in memory.
    /// </summary>
    public async Task TransformAsync(TextReader inputXml, TextWriter output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputXml);
        ArgumentNullException.ThrowIfNull(output);
        if (WillStreamFromReader())
        {
            await StreamTransformAsync(inputXml, output, ct).ConfigureAwait(false);
            return;
        }
        var xml = await inputXml.ReadToEndAsync(ct).ConfigureAwait(false);
        var result = await TransformAsync(xml, ct).ConfigureAwait(false);
        await output.WriteAsync(result.AsMemory(), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams XML from a <see cref="Stream"/> and writes the serialized primary result
    /// incrementally to a <see cref="TextWriter"/>. Requires the stylesheet's initial mode
    /// to be streamable; otherwise an <see cref="XsltException"/> is thrown by the engine.
    /// </summary>
    /// <remarks>
    /// Cancellation is not transactional — content already delivered to <paramref name="output"/>
    /// before cancellation cannot be retracted.
    /// </remarks>
    public async Task TransformAsync(Stream inputXml, TextWriter output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputXml);
        ArgumentNullException.ThrowIfNull(output);
        if (_compiled == null)
            throw new InvalidOperationException("No stylesheet loaded. Call LoadStylesheetAsync first.");

        using var xmlReader = XmlReader.Create(inputXml, StreamedSourceReaderSettings(),
            _sourceDocumentUri?.AbsoluteUri ?? "");
        await StreamTransformAsync(xmlReader, output, ct).ConfigureAwait(false);
    }

    // The TextReader overloads read the input to its end before they transformed it, so with a
    // streamable stylesheet the whole input was held as one string, and memory grew with the
    // input: the CLI, which writes standard output through them, peaked at 331 MiB on 4 million
    // items, against 100 MiB for the same run written to a file through a Stream (xslt#464).
    private bool WillStreamFromReader() => !DisableStreaming && IsInitialModeStreamable();

    private async Task StreamTransformAsync(TextReader inputXml, TextWriter output, CancellationToken ct)
    {
        using var xmlReader = XmlReader.Create(inputXml, StreamedSourceReaderSettings(),
            _sourceDocumentUri?.AbsoluteUri ?? "");
        await StreamTransformAsync(xmlReader, output, ct).ConfigureAwait(false);
    }

    private XmlReaderSettings StreamedSourceReaderSettings() => new()
    {
        DtdProcessing = AllowDtdProcessing ? DtdProcessing.Parse : DtdProcessing.Ignore,
        Async = true,
        CloseInput = false,
    };

    private async Task StreamTransformAsync(XmlReader xmlReader, TextWriter output, CancellationToken ct)
    {
        if (_compiled == null)
            throw new InvalidOperationException("No stylesheet loaded. Call LoadStylesheetAsync first.");

        var options = BuildTransformOptions(hasSource: true, rawBox: null, ct: ct);
        var engine = new XsltTransformEngine(_compiled.Stylesheet, _compiled.TemplateIndex, SchemaProvider);
        try
        {
            await engine.TransformAsync(xmlReader, output, options).ConfigureAwait(false);
        }
        finally
        {
            LastTransformStreamed = engine.StreamedPrincipalInput;
            LastResultMarkup = engine.ResultMarkup;
        }
        await PublishSecondaryResultsAsync(engine, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Hands the secondary result documents to <see cref="ResultDocumentHandler"/> when one is
    /// set, and otherwise keeps them in <see cref="SecondaryResultDocuments"/>.
    /// </summary>
    private async Task PublishSecondaryResultsAsync(XsltTransformEngine engine, CancellationToken ct)
    {
        if (ResultDocumentHandler != null)
        {
            foreach (var (href, content) in engine.SecondaryResultDocuments)
            {
                var writer = ResultDocumentHandler(href);
                await writer.WriteAsync(content.AsMemory(), ct).ConfigureAwait(false);
                await writer.FlushAsync(ct).ConfigureAwait(false);
            }
            SecondaryResultDocuments = new Dictionary<string, string>();
            PrincipalResultTree = null;
        }
        else
        {
            SecondaryResultDocuments = engine.SecondaryResultDocuments;
            PrincipalResultTree = engine.PrincipalResultTree;
        }
    }

    /// <summary>
    /// Transforms XML from a <see cref="Stream"/> and writes to a <see cref="Stream"/>.
    /// When the loaded stylesheet's initial mode is streamable, the input stream is fed
    /// directly to the streaming engine without an intervening <c>ReadToEndAsync</c>,
    /// bounding peak memory. Non-streaming stylesheets retain the original buffered path.
    /// </summary>
    public async Task TransformAsync(Stream inputXml, Stream output, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(inputXml);
        ArgumentNullException.ThrowIfNull(output);

        if (_compiled != null && IsInitialModeStreamable())
        {
            var streamingWriter = new StreamWriter(output, leaveOpen: true);
            await using (streamingWriter.ConfigureAwait(false))
            {
                await TransformAsync(inputXml, (TextWriter)streamingWriter, ct).ConfigureAwait(false);
                await streamingWriter.FlushAsync(ct).ConfigureAwait(false);
            }
            return;
        }

        // Non-streaming path keeps the existing buffered behavior.
        using var reader = new StreamReader(inputXml, leaveOpen: true);
        var writer = new StreamWriter(output, leaveOpen: true);
        await using (writer.ConfigureAwait(false))
        {
            await TransformAsync(reader, writer, ct).ConfigureAwait(false);
            await writer.FlushAsync(ct).ConfigureAwait(false);
        }
    }

    private bool IsInitialModeStreamable()
    {
        if (_compiled == null) return false;
        // With no mode set, the stylesheet's default mode: the unnamed mode was taken.
        var key = Engine.XsltTransformEngine.EffectiveInitialMode(_compiled.Stylesheet,
            _initialMode != null ? ResolveQName(_initialMode, _initialModeNamespace) : null);
        return _compiled.Stylesheet.Modes.TryGetValue(key, out var mode) && mode.Streamable
            // Same fallback as the engine's string overload (xslt#298): a rule that reads outside
            // its matched element is evaluated against a tree, not streamed.
            && !StreamedScopeEscapeDetector.AnyStreamableRuleEscapesItsMatch(_compiled.Stylesheet);
    }

    /// <summary>
    /// Optional callback that provides a <see cref="TextWriter"/> for each secondary result document
    /// produced by <c>xsl:result-document</c>. When set, secondary documents are written directly
    /// to the provided writer instead of accumulating in <see cref="SecondaryResultDocuments"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The callback receives the <c>href</c> value from <c>xsl:result-document</c> and must return
    /// a <see cref="TextWriter"/>. The caller is responsible for disposing the writer after
    /// <see cref="TransformAsync(string?, CancellationToken)"/> completes.
    /// </para>
    /// <example>
    /// <code>
    /// transformer.ResultDocumentHandler = href =>
    ///     new StreamWriter(File.Create($"output/{href}"));
    ///
    /// await transformer.TransformAsync(inputXml);
    /// // Secondary documents have been written to files.
    /// // SecondaryResultDocuments will be empty when a handler is set.
    /// </code>
    /// </example>
    /// </remarks>
    public Func<string, TextWriter>? ResultDocumentHandler { get; set; }

    private static QName ResolveQName(string name, string? namespaceUri)
    {
        // EQName syntax: Q{uri}local. Check it BEFORE looking for a prefix separator — the URI
        // almost always contains a colon, so the prefix split tore "Q{http://example/x}main"
        // into prefix "Q{http" and local name "//example/x}main", and the lookup then failed
        // reporting a name the caller never wrote. EQName is the only way to name a component
        // in a namespace through this string API, since there is no prefix to bind.
        if (name.StartsWith("Q{", StringComparison.Ordinal))
        {
            var close = name.IndexOf('}', 2);
            if (close > 0)
            {
                var uri = name[2..close];
                var local = name[(close + 1)..];
                return new QName(
                    string.IsNullOrEmpty(uri) ? NamespaceId.None : StylesheetParser.ResolveNamespaceUri(uri),
                    local)
                { ExpandedNamespace = string.IsNullOrEmpty(uri) ? null : uri };
            }
        }

        var colonIdx = name.IndexOf(':', StringComparison.Ordinal);
        if (colonIdx > 0)
        {
            var prefix = name[..colonIdx];
            var localName = name[(colonIdx + 1)..];
            var nsId = namespaceUri != null
                ? StylesheetParser.ResolveNamespaceUri(namespaceUri)
                : NamespaceId.None;
            // The URI the caller gave goes with the name. Without it, matching resolved the
            // PREFIX through the stylesheet's own bindings, so "my:temp" in one namespace found
            // the stylesheet's my:temp in another (W3C call-template-0105 expects XTDE0040).
            return new QName(nsId, localName, prefix) { ExpandedNamespace = string.IsNullOrEmpty(namespaceUri) ? null : namespaceUri };
        }
        var nsIdFallback = namespaceUri != null
            ? StylesheetParser.ResolveNamespaceUri(namespaceUri)
            : NamespaceId.None;
        return new QName(nsIdFallback, name) { ExpandedNamespace = string.IsNullOrEmpty(namespaceUri) ? null : namespaceUri };
    }
}

/// <summary>
/// Adapts XQueryParserFacade to IExpressionParser for XSLT stylesheet parsing.
/// </summary>
internal sealed class XQueryExpressionParser : ITypeNamespaceAwareExpressionParser
{
    // XSLT/XPath retains the namespace axis (deprecated but optional) — let it through.
    // XQuery's XQST0134 only applies when this parser is invoked from a pure XQuery context.
    // AllowRawAmpersand: XPath string literals have no entity references — the '&amp;' in the
    // stylesheet source was already decoded to '&' by the XML parser before the XPath expression
    // reached us — so a bare '&' is a literal ampersand (e.g. select="'Special characters$&amp;'").
    // NormalizeLineEndings: an XPath expression reaching us has already been parsed as XML, so
    // a CR inside a string literal came from a &#xD; character reference — DATA, which XML 1.0
    // §2.11 exempts from line-ending normalization. XQueryParserFacade.Parse otherwise applies
    // XQuery's query-SOURCE rule (§A.2.1) a second time and cannot tell the two apart:
    //
    //     string-to-codepoints('&#x9;&#xa;&#xd;')   gave 9 10 10, must be 9 10 13
    //
    // The flag arrived in PhoenixmlDb.XQuery 1.6.7, which this now pins.
    private readonly XQueryParserFacade _parser = new()
    {
        AllowNamespaceAxis = true,
        AllowRawAmpersand = true,
        NormalizeLineEndings = false
    };

    public XQueryExpression Parse(string expression)
    {
        return _parser.Parse(expression);
    }

    public XQueryExpression Parse(string expression, Func<string, string?> typeNamespaceResolver)
        => _parser.Parse(expression, typeNamespaceResolver);
}
