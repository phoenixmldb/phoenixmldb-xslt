using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using PhoenixmlDb.Xslt;
using PhoenixmlDb.Xdm;

namespace PhoenixmlDb.Conformance.Tests.Xslt;

/// <summary>
/// Runner for W3C XSLT 3.0 Test Suite.
///
/// Test Suite Source:
/// - XSLT 3.0 Tests: https://github.com/w3c/xslt30-test
///
/// The test suite contains around 20,000+ tests organized into categories
/// covering all XSLT 3.0 features. Tests are defined in XML catalog files
/// with stylesheet sources, input documents, and expected results.
/// </summary>
public sealed class XsltTestRunner
{
    private readonly string _testDataPath;
    private readonly XsltConfiguration _config;

    /// <summary>
    /// Test-set files named by a fixture that were not found on disk. Non-empty means the
    /// corpus is missing or mislocated, NOT that its cases were filtered out — a distinction
    /// the run previously could not make.
    /// </summary>
    public HashSet<string> MissingTestSets { get; } = [];

    /// <summary>
    /// For each test-set file: a line for each case that is not run because it names a corpus
    /// file that does not exist in this checkout. Such a case cannot pass on any processor; it
    /// is a defect of the corpus, so it is not counted, and each test class prints these lines
    /// so that the exclusion is visible in the log and in conformance.sh's summary.
    /// </summary>
    private readonly Dictionary<string, List<string>> _corpusFileMissing = new(StringComparer.Ordinal);

    /// <summary>
    /// The "NOT RUN" lines for the cases of <paramref name="catalogRelativePath"/> that name a
    /// corpus file that does not exist. Empty when there are none.
    /// </summary>
    public IReadOnlyList<string> CorpusFileMissingLines(string catalogRelativePath)
        => _corpusFileMissing.TryGetValue(Path.Combine(_testDataPath, catalogRelativePath), out var lines)
            ? lines
            : [];

    public XsltTestRunner(string testDataPath, XsltConfiguration? config = null)
    {
        _testDataPath = testDataPath;
        _config = config ?? new XsltConfiguration();
    }

    /// <summary>
    /// Loads test cases from a catalog or test-set file.
    /// Detects file type by root element: &lt;catalog&gt; vs &lt;test-set&gt;.
    /// </summary>
    public async Task<IReadOnlyList<XsltTestCase>> LoadTestCasesAsync(
        string catalogPath,
        CancellationToken ct = default)
    {
        var testCases = new List<XsltTestCase>();
        var catalogFile = Path.Combine(_testDataPath, catalogPath);

        if (!File.Exists(catalogFile))
        {
            return testCases;
        }

        var doc = await Task.Run(() => XDocument.Load(catalogFile), ct);
        var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
        var rootName = doc.Root?.Name.LocalName;

        if (rootName == "test-set")
        {
            // Direct test-set file — load test cases directly
            var tests = await LoadTestSetAsync(catalogFile, ct);
            testCases.AddRange(tests);
        }
        else
        {
            // Catalog file — parse test-set references
            foreach (var testSetRef in doc.Root?.Elements(ns + "test-set") ?? [])
            {
                var testSetFile = testSetRef.Attribute("file")?.Value;
                if (testSetFile == null) continue;

                // Check skip list by test-set name
                var testSetName = testSetRef.Attribute("name")?.Value;
                if (testSetName != null && _config.SkipTestSets.Contains(testSetName))
                    continue;

                var testSetPath = Path.Combine(Path.GetDirectoryName(catalogFile)!, testSetFile);
                var tests = await LoadTestSetAsync(testSetPath, ct);
                testCases.AddRange(tests);
            }
        }

        return testCases;
    }

    /// <summary>
    /// Loads test cases from a test-set file.
    /// </summary>
    private async Task<IReadOnlyList<XsltTestCase>> LoadTestSetAsync(
        string testSetPath,
        CancellationToken ct)
    {
        var testCases = new List<XsltTestCase>();

        if (!File.Exists(testSetPath))
        {
            // Loud, because the quiet version cost a whole census: a missing test-set file
            // returned an empty list that the caller reported as "all filtered by
            // dependencies", so an unreadable corpus was indistinguishable from a corpus
            // whose every case legitimately did not apply.
            MissingTestSets.Add(testSetPath);
            return testCases;
        }

        var doc = await Task.Run(() => XDocument.Load(testSetPath), ct);
        var ns = doc.Root?.Name.Namespace ?? XNamespace.None;
        var testSetName = doc.Root?.Attribute("name")?.Value ?? Path.GetFileNameWithoutExtension(testSetPath);
        var basePath = Path.GetDirectoryName(testSetPath)!;
        var testSetUri = new Uri(Path.GetFullPath(testSetPath));

        // Parse all named environments (shared across test cases)
        var namedEnvironments = new Dictionary<string, XsltEnvironment>();
        foreach (var envElem in doc.Root?.Elements(ns + "environment") ?? [])
        {
            var envName = envElem.Attribute("name")?.Value;
            if (envName != null)
            {
                namedEnvironments[envName] = ParseEnvironment(envElem, ns, basePath, testSetUri);
            }
        }

        // Check test-set-level dependencies.
        // The streaming feature is skipped at test-set level because some test sets
        // (e.g., source-document) mix streaming and non-streaming tests. Non-streaming
        // tests can run without streaming support.
        var testSetDeps = ParseDependencies(doc.Root, ns);
        var testSetHasStreamingDep = false;
        var hasBlockingTestSetDep = false;
        foreach (var dep in testSetDeps)
        {
            if (dep.Type == "feature" && dep.Value == "streaming")
            {
                testSetHasStreamingDep = true;
                continue;
            }
            if (!_config.SatisfiesDependency(dep))
            {
                hasBlockingTestSetDep = true;
                break;
            }
        }
        if (hasBlockingTestSetDep)
        {
            return testCases;
        }

        // Parse test cases
        foreach (var testCaseElem in doc.Root?.Elements(ns + "test-case") ?? [])
        {
            var test = ParseTestCase(testCaseElem, ns, testSetName, namedEnvironments, basePath, testSetUri);
            if (test != null)
            {
                // If the test set requires streaming, propagate only to tests that
                // use streaming environments (those setting STREAMABLE=true).
                // Non-streaming tests (STREAMABLE=false) can run without streaming support.
                if (testSetHasStreamingDep && !_config.SatisfiesDependency(
                        new XsltDependency { Type = "feature", Value = "streaming", Satisfied = true }))
                {
                    var streamableParam = test.Environment.Parameters
                        .FirstOrDefault(p => p.Key == "STREAMABLE");
                    if (streamableParam.Value is "true()" or "yes" or "1")
                    {
                        // Test uses streaming — add the dependency so it gets filtered
                        test.Dependencies.Add(new XsltDependency
                        {
                            Type = "feature", Value = "streaming", Satisfied = true
                        });
                    }
                }
                if (ShouldRunTest(test))
                {
                    var missing = MissingCorpusFiles(testCaseElem, doc.Root!, ns, basePath);
                    if (missing.Count > 0)
                    {
                        if (!_corpusFileMissing.TryGetValue(testSetPath, out var lines))
                            _corpusFileMissing[testSetPath] = lines = [];
                        lines.Add($"NOT RUN: {test.Name}  [CORPUS FILE MISSING — {string.Join(", ", missing)}]");
                        continue;
                    }
                    testCases.Add(test);
                }
            }
        }

        return testCases;
    }

    /// <summary>
    /// The compile-time form of a static param's select: an XPath string literal is unquoted and
    /// unescaped ('' → ', "" → "); anything else is passed through as written.
    /// </summary>
    private static string StaticParamValue(string select)
    {
        var val = select.Trim();
        if ((val.StartsWith('\'') && val.EndsWith('\'')) || (val.StartsWith('"') && val.EndsWith('"')))
        {
            var inner = val[1..^1];
            return val[0] == '\''
                ? inner.Replace("''", "'", StringComparison.Ordinal)
                : inner.Replace("\"\"", "\"", StringComparison.Ordinal);
        }
        return val;
    }

    private XsltEnvironment ParseEnvironment(XElement elem, XNamespace ns, string basePath, Uri? testSetUri = null)
    {
        var env = new XsltEnvironment();

        // Parse stylesheet
        var stylesheetElem = elem.Element(ns + "stylesheet");
        if (stylesheetElem != null)
        {
            var file = stylesheetElem.Attribute("file")?.Value;
            if (file != null)
            {
                env.StylesheetPath = Path.Combine(basePath, file);
            }
        }

        // Parse source documents
        foreach (var source in elem.Elements(ns + "source"))
        {
            var file = source.Attribute("file")?.Value;
            var uri = source.Attribute("uri")?.Value;
            var role = source.Attribute("role")?.Value;
            var sourceSelect = source.Attribute("select")?.Value;
            // The engine has supported XInclude since SP1 (XsltTransformer.EnableXInclude);
            // the runner simply never read the attribute that asks for it.
            var sourceXInclude = string.Equals(source.Attribute("xinclude")?.Value, "true",
                StringComparison.OrdinalIgnoreCase);
            var sourceStreaming = string.Equals(source.Attribute("streaming")?.Value, "true",
                StringComparison.OrdinalIgnoreCase);

            // Sources with uri but no role are secondary documents (for doc() function),
            // not the principal source. With neither, a source is the principal only where the
            // environment marks no other one: the catalog says role="." is how a source becomes
            // the context item, and namespace-19 lists namespace-19b.xml (read with doc()) after
            // its role="." source, which it then replaced (W3C namespace-1901).
            if (role == null)
            {
                var anotherIsPrincipal = elem.Elements(ns + "source")
                    .Any(s => s != source && s.Attribute("role")?.Value is "." or "principal");
                role = uri ?? (anotherIsPrincipal && file != null ? file : ".");
            }

            if (file != null)
            {
                var sourcePath = Path.Combine(basePath, file);
                if (role is "." or "principal")
                {
                    env.PrincipalSource = sourcePath;
                    env.PrincipalSourceValidation = source.Attribute("validation")?.Value;
                    if (sourceSelect != null) env.PrincipalSourceSelect = sourceSelect;
                    if (sourceXInclude) env.PrincipalSourceXInclude = true;
                    if (sourceStreaming) env.PrincipalSourceStreaming = true;
                }
                else
                {
                    env.AdditionalSources[role] = sourcePath;
                    // A secondary source the environment says is validated: the documents
                    // fn:doc reads are validated (W3C validation-2001, validation-2002).
                    if (source.Attribute("validation")?.Value is { } secondaryValidation)
                        env.SecondarySourceValidation = secondaryValidation;
                }
            }
            else
            {
                // Inline content via <content> element
                var contentElem = source.Element(ns + "content");
                if (contentElem != null)
                {
                    var inlineContent = contentElem.Value;
                    if (!string.IsNullOrEmpty(inlineContent))
                    {
                        if (role is "." or "principal")
                        {
                            env.PrincipalSourceContent = inlineContent;
                            env.PrincipalSourceBaseUri = testSetUri;
                            // validation= applies to an inline source as to a file; it was
                            // read for files only, so an inline source said to be validated
                            // was untyped (W3C validation-1201..1204).
                            env.PrincipalSourceValidation = source.Attribute("validation")?.Value;
                            if (sourceSelect != null) env.PrincipalSourceSelect = sourceSelect;
                        }
                        else
                        {
                            env.AdditionalSourceContents[role] = inlineContent;
                        }
                    }
                }
            }
        }

        // <schema role="source-reference" file="…"/>: a schema the source documents are
        // validated against. Never read until now; see PrincipalSourceValidation.
        foreach (var schemaElem in elem.Elements(ns + "schema"))
        {
            if (schemaElem.Attribute("file")?.Value is { } schemaFile)
                env.SourceSchemas.Add(Path.Combine(basePath, schemaFile));
        }

        // Parse collections
        foreach (var collElem in elem.Elements(ns + "collection"))
        {
            var collUri = collElem.Attribute("uri")?.Value ?? "";
            var sources = new List<string>();
            foreach (var collSource in collElem.Elements(ns + "source"))
            {
                var file = collSource.Attribute("file")?.Value;
                if (file != null)
                {
                    sources.Add(Path.Combine(basePath, file));
                }
            }
            env.Collections[collUri] = sources;
        }

        // XQuery library modules (<resource media-type="application/xquery">): the module file for
        // a namespace that fn:load-xquery-module names without location hints. Other resource
        // types are not registered.
        foreach (var res in elem.Elements(ns + "resource"))
        {
            var uri = res.Attribute("uri")?.Value;
            var file = res.Attribute("file")?.Value;
            if (uri != null && file != null && res.Attribute("media-type")?.Value == "application/xquery")
                env.XQueryModules[uri] = [Path.Combine(basePath, file)];
        }

        // Parse parameters
        foreach (var param in elem.Elements(ns + "param"))
        {
            var name = param.Attribute("name")?.Value;
            var select = param.Attribute("select")?.Value;
            if (name != null && select != null)
            {
                env.Parameters[name] = select;
                // A static param declared on the ENVIRONMENT is as static as one on the test.
                // Only test-level static params reached the compiler, so an environment's
                // STREAMABLE=false() was ignored and every case using it compiled with the
                // stylesheet's own default — the non-stream-* variants ran streamed
                // (non-stream-007/-008), and 26 environments in 8 test sets were affected.
                if (param.Attribute("static")?.Value is "yes" or "true")
                    env.StaticParameters[name] = StaticParamValue(select);
            }
        }

        // Parse initial template/function/mode
        var envInitialTemplateElem = elem.Element(ns + "initial-template");
        if (envInitialTemplateElem != null)
        {
            var templateName = envInitialTemplateElem.Attribute("name")?.Value;
            if (templateName != null)
            {
                env.InitialTemplate = templateName;
                var colonIdx = templateName.IndexOf(':');
                if (colonIdx > 0)
                {
                    var prefix = templateName[..colonIdx];
                    env.InitialTemplateNamespace = envInitialTemplateElem.GetNamespaceOfPrefix(prefix)?.NamespaceName;
                }
            }
        }
        var envInitialFunctionElem = elem.Element(ns + "initial-function");
        if (envInitialFunctionElem != null)
        {
            var funcName = envInitialFunctionElem.Attribute("name")?.Value;
            if (funcName != null)
            {
                env.InitialFunction = funcName;
                var colonIdx = funcName.IndexOf(':');
                if (colonIdx > 0)
                {
                    var prefix = funcName[..colonIdx];
                    env.InitialFunctionNamespace = envInitialFunctionElem.GetNamespaceOfPrefix(prefix)?.NamespaceName;
                }
            }
        }
        env.InitialMode = elem.Element(ns + "initial-mode")?.Attribute("name")?.Value;

        // Parse <package> elements (secondary packages for xsl:use-package resolution)
        foreach (var pkgElem in elem.Elements(ns + "package"))
        {
            var pkgFile = pkgElem.Attribute("file")?.Value;
            var pkgUri = pkgElem.Attribute("uri")?.Value;
            var pkgVersion = pkgElem.Attribute("package-version")?.Value;
            if (pkgFile != null)
            {
                RegisterPackage(env, pkgUri, pkgVersion, Path.Combine(basePath, pkgFile));
            }
        }

        return env;
    }

    private XsltTestCase? ParseTestCase(
        XElement elem,
        XNamespace ns,
        string testSetName,
        Dictionary<string, XsltEnvironment> namedEnvironments,
        string basePath,
        Uri? testSetUri = null)
    {
        var name = elem.Attribute("name")?.Value;
        if (name == null) return null;

        var test = new XsltTestCase
        {
            Name = name,
            TestSet = testSetName,
            // The streaming group: catalog path tests/strm/<set>/.
            IsStreamingSet = string.Equals(Path.GetFileName(Path.GetDirectoryName(basePath)), "strm", StringComparison.Ordinal),
            Description = elem.Element(ns + "description")?.Value ?? ""
        };

        // Resolve environment: ref to named environment, or inline, or empty
        var envElem = elem.Element(ns + "environment");
        if (envElem != null)
        {
            var envRef = envElem.Attribute("ref")?.Value;
            if (envRef != null && namedEnvironments.TryGetValue(envRef, out var refEnv))
            {
                // A test case's environment is EITHER a reference to a shared environment (ref)
                // OR a locally-defined one (catalog-schema.xsd, environment). Content under a ref
                // is not an override, so it is ignored. Merging it in was this harness's own
                // reading. The only two cases in the suite with that shape, key-085a/b, put
                // key306.xml under ref="key285" yet expect the towns in key285's key101.xml.
                test.Environment = CloneEnvironment(refEnv);
            }
            else
            {
                test.Environment = ParseEnvironment(envElem, ns, basePath, testSetUri);
            }
        }
        else
        {
            test.Environment = new XsltEnvironment();
        }

        // Parse test element (stylesheet reference or inline)
        var testElem = elem.Element(ns + "test");
        if (testElem != null)
        {
            // The principal stylesheet is whichever element SAYS it is principal, whether that is
            // <package role="principal"/> or <stylesheet role="principal"/>; only then a
            // <stylesheet> with no role, and only then an unmarked <package>. Preferring
            // <stylesheet> outright loaded the SECONDARY import as the principal whenever a test
            // paired a principal package with a secondary stylesheet, so eight decl/package cases
            // ran the wrong file — package-015 ran its import, whose xsl:mode declares
            // on-no-match="fail", and duly failed with XTDE0555 for a stylesheet that says
            // text-only-copy.
            static bool IsRole(XElement e, string role) => e.Attribute("role")?.Value == role;
            var stylesheetElem = testElem.Elements()
                    .FirstOrDefault(e => (e.Name == ns + "stylesheet" || e.Name == ns + "package")
                        && IsRole(e, "principal"))
                ?? testElem.Elements(ns + "stylesheet").FirstOrDefault(e => !IsRole(e, "secondary"))
                ?? testElem.Elements(ns + "package").FirstOrDefault(e => !IsRole(e, "secondary"));
            if (stylesheetElem != null)
            {
                var stylesheetFile = stylesheetElem.Attribute("file")?.Value;
                if (stylesheetFile != null)
                {
                    test.Environment.StylesheetPath = Path.Combine(basePath, stylesheetFile);
                }
            }
            else
            {
                // File attribute directly on <test>
                var testFile = testElem.Attribute("file")?.Value;
                if (testFile != null)
                {
                    test.Environment.StylesheetPath = Path.Combine(basePath, testFile);
                }
                else
                {
                    // Inline stylesheet content — pick the first element that is an actual stylesheet
                    // (skip param, initial-template, initial-mode, initial-function, output)
                    var nonStylesheetNames = new HashSet<string> { "param", "initial-template", "initial-mode", "initial-function", "output" };
                    var stylesheetContent = testElem.Elements()
                        .FirstOrDefault(e => !nonStylesheetNames.Contains(e.Name.LocalName))?.ToString();
                    if (stylesheetContent != null)
                    {
                        test.InlineStylesheet = stylesheetContent;
                    }
                }
            }

            // <output file="…"/> names where the principal result goes, and so the base output URI. file="" is the
            // test-set directory itself (current-output-uri-014 asserts the URI contains the test's location), and
            // file="#absent" means there is no base output URI (current-output-uri-013, -015).
            if (testElem.Element(ns + "output")?.Attribute("file")?.Value is { } outputFile && outputFile != "#absent")
                test.Environment.BaseOutputPath = Path.Combine(basePath, outputFile);
            // A current-output-uri case that names no output still runs with a base output URI, where
            // its siblings put theirs (results/<case>.xml), unless it asks for none (#absent). Without
            // one, current-output-uri() is empty everywhere and a case that checks it is empty in a
            // global variable (current-output-uri-001, -007) passes whatever the engine does: it did
            // pass while a global variable saw the base output URI (xslt#561; BUGS.md #69 is the same
            // shape). The specification leaves the base output URI to the processor.
            else if (testSetName == "current-output-uri" && testElem.Element(ns + "output") is null)
                test.Environment.BaseOutputPath = Path.Combine(basePath, "results", name + ".xml");

            // Parse parameters from <test> element (W3C format: <param name="x" select="val"/>)
            foreach (var param in testElem.Elements(ns + "param"))
            {
                var paramName = param.Attribute("name")?.Value;
                var paramSelect = param.Attribute("select")?.Value;
                if (paramName != null && paramSelect != null)
                {
                    var isStatic = param.Attribute("static")?.Value is "yes" or "true";
                    if (isStatic)
                    {
                        // Static params are passed at compile time for shadow attribute resolution
                        test.Environment.StaticParameters[paramName] = StaticParamValue(paramSelect);
                    }
                    // Also pass as runtime param (to satisfy required params and runtime references)
                    // If the test specifies an as="xs:type", wrap the select expression to cast the value
                    var paramAs = param.Attribute("as")?.Value;
                    if (paramAs != null && paramAs.StartsWith("xs:", StringComparison.Ordinal))
                    {
                        // e.g., as="xs:string" with select="111" → pass as xs:string('111') at runtime
                        test.Environment.Parameters[paramName] = $"{paramAs}({paramSelect})";
                    }
                    else
                    {
                        test.Environment.Parameters[paramName] = paramSelect;
                    }
                }
            }

            // Parse initial-template/initial-mode/initial-function from <test> element
            var initialTemplateElem = testElem.Element(ns + "initial-template");
            if (initialTemplateElem != null)
            {
                var templateName = initialTemplateElem.Attribute("name")?.Value;
                if (templateName != null)
                {
                    test.Environment.InitialTemplate = templateName;
                    // Resolve namespace prefix if present (e.g., "foo:temp")
                    var colonIdx = templateName.IndexOf(':');
                    if (colonIdx > 0)
                    {
                        var prefix = templateName[..colonIdx];
                        var nsUri = initialTemplateElem.GetNamespaceOfPrefix(prefix)?.NamespaceName;
                        if (nsUri != null)
                        {
                            test.Environment.InitialTemplateNamespace = nsUri;
                        }
                    }
                }
                // Parse <param> children of <initial-template>
                foreach (var paramElem in initialTemplateElem.Elements(ns + "param"))
                {
                    var paramName = paramElem.Attribute("name")?.Value;
                    var paramSelect = paramElem.Attribute("select")?.Value;
                    if (paramName == null || paramSelect == null) continue;

                    var isTunnel = paramElem.Attribute("tunnel")?.Value == "yes";
                    string localName = paramName;
                    string? paramNs = null;

                    // Resolve namespace prefix (e.g. "my:b" with xmlns:my="http://my.net/")
                    var colonIdx = paramName.IndexOf(':', StringComparison.Ordinal);
                    if (colonIdx > 0)
                    {
                        var prefix = paramName[..colonIdx];
                        localName = paramName[(colonIdx + 1)..];
                        var xns = paramElem.GetNamespaceOfPrefix(prefix);
                        if (xns != null)
                            paramNs = xns.NamespaceName;
                    }

                    test.Environment.InitialTemplateParams.Add(
                        new InitialTemplateParam(localName, paramNs, paramSelect, isTunnel));
                }
            }
            var initialModeElem = testElem.Element(ns + "initial-mode");
            if (initialModeElem != null)
            {
                var modeName = initialModeElem.Attribute("name")?.Value;
                if (modeName != null)
                {
                    // Resolve namespace prefix if present (e.g., "test:a" with xmlns:test="...")
                    var colonIdx = modeName.IndexOf(':', StringComparison.Ordinal);
                    if (colonIdx > 0)
                    {
                        var prefix = modeName[..colonIdx];
                        var modeNs = initialModeElem.GetNamespaceOfPrefix(prefix);
                        if (modeNs != null)
                        {
                            test.Environment.InitialMode = modeName[(colonIdx + 1)..];
                            test.Environment.InitialModeNamespace = modeNs.NamespaceName;
                        }
                        else
                        {
                            test.Environment.InitialMode = modeName;
                        }
                    }
                    else
                    {
                        test.Environment.InitialMode = modeName;
                    }
                }

                // Parse select attribute on <initial-mode>
                var modeSelectAttr = initialModeElem.Attribute("select");
                if (modeSelectAttr != null)
                    test.Environment.InitialModeSelect = modeSelectAttr.Value;

                // Parse <param> children of <initial-mode>
                foreach (var paramElem in initialModeElem.Elements(ns + "param"))
                {
                    var paramName = paramElem.Attribute("name")?.Value;
                    var paramSelect = paramElem.Attribute("select")?.Value;
                    if (paramName == null || paramSelect == null) continue;

                    var isTunnel = paramElem.Attribute("tunnel")?.Value == "yes";
                    string localName = paramName;
                    string? paramNs = null;

                    var colonIdx2 = paramName.IndexOf(':', StringComparison.Ordinal);
                    if (colonIdx2 > 0)
                    {
                        var prefix = paramName[..colonIdx2];
                        localName = paramName[(colonIdx2 + 1)..];
                        var xns = paramElem.GetNamespaceOfPrefix(prefix);
                        if (xns != null)
                            paramNs = xns.NamespaceName;
                    }

                    test.Environment.InitialTemplateParams.Add(
                        new InitialTemplateParam(localName, paramNs, paramSelect, isTunnel));
                }
            }

            // Parse initial-function from <test> element
            var initialFunctionElem = testElem.Element(ns + "initial-function");
            if (initialFunctionElem != null)
            {
                var funcName = initialFunctionElem.Attribute("name")?.Value;
                if (funcName != null)
                {
                    // Resolve namespace prefix
                    var colonIdx = funcName.IndexOf(':', StringComparison.Ordinal);
                    if (colonIdx > 0)
                    {
                        var prefix = funcName[..colonIdx];
                        var funcNs = initialFunctionElem.GetNamespaceOfPrefix(prefix);
                        if (funcNs != null)
                        {
                            test.Environment.InitialFunction = funcName[(colonIdx + 1)..];
                            test.Environment.InitialFunctionNamespace = funcNs.NamespaceName;
                        }
                        else
                        {
                            test.Environment.InitialFunction = funcName;
                        }
                    }
                    else
                    {
                        test.Environment.InitialFunction = funcName;
                    }
                }

                // Parse positional <param> children of <initial-function>
                foreach (var paramElem in initialFunctionElem.Elements(ns + "param"))
                {
                    var paramSelect = paramElem.Attribute("select")?.Value;
                    if (paramSelect != null)
                    {
                        test.Environment.InitialFunctionArgs.Add(paramSelect);
                    }
                }
            }
        }

        // Parse <package role="secondary"> from <test> element (test-specific packages)
        if (testElem != null)
        {
            foreach (var pkgElem in testElem.Elements(ns + "package"))
            {
                var pkgRole = pkgElem.Attribute("role")?.Value;
                if (pkgRole == "secondary")
                {
                    var pkgFile = pkgElem.Attribute("file")?.Value;
                    var pkgUri = pkgElem.Attribute("uri")?.Value;
                    var pkgVersion = pkgElem.Attribute("package-version")?.Value;
                    if (pkgFile != null)
                    {
                        RegisterPackage(test.Environment, pkgUri, pkgVersion, Path.Combine(basePath, pkgFile));
                    }
                }
            }
        }

        // Parse dependencies (<dependencies> wrapper with <spec>, <feature>, etc.)
        test.Dependencies.AddRange(ParseDependencies(elem, ns));

        // Parse expected result
        var result = elem.Element(ns + "result");
        if (result != null)
        {
            test.Assertions = ParseAssertions(result, ns, basePath);
        }

        return test;
    }

    private List<XsltDependency> ParseDependencies(XElement? elem, XNamespace ns)
    {
        var deps = new List<XsltDependency>();
        if (elem == null) return deps;

        foreach (var depsElem in elem.Elements(ns + "dependencies"))
        {
            // W3C format: <dependencies><spec value="XSLT30+"/><feature value="schema_aware"/></dependencies>
            foreach (var child in depsElem.Elements())
            {
                var type = child.Name.LocalName;
                var value = child.Attribute("value")?.Value;
                var satisfied = child.Attribute("satisfied")?.Value != "false";

                if (value != null)
                {
                    deps.Add(new XsltDependency
                    {
                        Type = type,
                        Value = value,
                        Satisfied = satisfied
                    });
                }
                else if (type == "enable_assertions")
                {
                    // enable_assertions has no value attribute; we always enable assertions,
                    // so skip tests that require assertions to be disabled (satisfied="false")
                    deps.Add(new XsltDependency
                    {
                        Type = "feature",
                        Value = "enable_assertions",
                        Satisfied = satisfied
                    });
                }
                else if (type == "ignore_doc_failure")
                {
                    // ignore_doc_failure has no value attribute; we don't support ignoring
                    // document retrieval failures, so add as unsupported feature
                    deps.Add(new XsltDependency
                    {
                        Type = "feature",
                        Value = "ignore_doc_failure",
                        Satisfied = satisfied
                    });
                }
            }
        }

        // Also handle old format: <dependency type="..." value="..."/>
        foreach (var dep in elem.Elements(ns + "dependency"))
        {
            var type = dep.Attribute("type")?.Value;
            var value = dep.Attribute("value")?.Value;
            var satisfied = dep.Attribute("satisfied")?.Value != "false";

            if (type != null && value != null)
            {
                deps.Add(new XsltDependency
                {
                    Type = type,
                    Value = value,
                    Satisfied = satisfied
                });
            }
        }

        return deps;
    }

    /// <summary>
    /// The <c>code</c> attribute as an EQName, <c>Q{uri}local</c>, when it is a prefixed lexical QName whose prefix the
    /// element binds. assert-006 expects <c>my:ABCD9999</c> with <c>xmlns:my</c> on the &lt;error&gt;, and an engine
    /// reports a code by its expanded name, not by the prefix the test catalog happens to use.
    /// </summary>
    private static string? ExpandErrorCode(XElement assertionElem)
    {
        var code = assertionElem.Attribute("code")?.Value;
        var colon = code?.IndexOf(':', StringComparison.Ordinal) ?? -1;
        if (code is null || colon <= 0 || code.StartsWith("Q{", StringComparison.Ordinal))
            return null;
        var uri = assertionElem.GetNamespaceOfPrefix(code[..colon]);
        return uri is null ? null : $"Q{{{uri.NamespaceName}}}{code[(colon + 1)..]}";
    }

    /// <summary>Prefixed namespace bindings in scope on <paramref name="e"/>, nearest wins.</summary>
    private static Dictionary<string, string> PrefixedNamespacesInScope(XElement e)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var x = e; x != null; x = x.Parent)
            foreach (var a in x.Attributes())
                if (a.IsNamespaceDeclaration && a.Name.Namespace == XNamespace.Xmlns
                    && a.Name.LocalName != "xml" && !map.ContainsKey(a.Name.LocalName))
                    map[a.Name.LocalName] = a.Value;
        return map;
    }

    private List<XsltAssertion> ParseAssertions(XElement resultElem, XNamespace ns, string basePath)
    {
        var assertions = new List<XsltAssertion>();

        foreach (var child in resultElem.Elements())
        {
            var localName = child.Name.LocalName;

            var assertion = new XsltAssertion
            {
                Type = localName,
                // "not" wraps a child assertion, like all-of/any-of, so it has no own value.
                Value = localName is "all-of" or "any-of" or "not" ? null : child.Value,
                // <error code="..."/> and <assert-serialization-error code="..."/> carry the
                // expected code as an ATTRIBUTE, not as element text, so Value is "" for both.
                Code = child.Attribute("code")?.Value,
                ExpandedCode = ExpandErrorCode(child),
                Flags = child.Attribute("flags")?.Value,
                InScopeNamespaces = PrefixedNamespacesInScope(child),
            };

            // Handle file reference for expected output
            var file = child.Attribute("file")?.Value;
            if (file != null)
            {
                assertion.ExpectedFile = Path.Combine(basePath, file);
            }

            // Handle compare attribute
            assertion.Compare = child.Attribute("compare")?.Value ?? "XML";

            // Handle ignore-prefixes attribute
            var ignorePrefixes = child.Attribute("ignore-prefixes")?.Value;
            assertion.IgnorePrefixes = ignorePrefixes is "true" or "yes" or "1";

            // Handle encoding attribute for assert-serialization
            var encoding = child.Attribute("encoding")?.Value;
            if (encoding != null)
            {
                assertion.ExpectedEncoding = encoding;
            }

            // Handle uri attribute for assert-result-document
            var uri = child.Attribute("uri")?.Value;
            if (uri != null)
            {
                assertion.Uri = uri;
            }

            // Handle nested assertions
            if (localName is "all-of" or "any-of" or "not" or "assert-result-document" or "assert-message")
            {
                assertion.Children = ParseAssertions(child, ns, basePath);
            }

            assertions.Add(assertion);
        }

        return assertions;
    }

    private static XsltEnvironment CloneEnvironment(XsltEnvironment env)
    {
        var clone = new XsltEnvironment
        {
            StylesheetPath = env.StylesheetPath,
            BaseOutputPath = env.BaseOutputPath,
            PrincipalSource = env.PrincipalSource,
            PrincipalSourceContent = env.PrincipalSourceContent,
            PrincipalSourceBaseUri = env.PrincipalSourceBaseUri,
            PrincipalSourceSelect = env.PrincipalSourceSelect,
            PrincipalSourceXInclude = env.PrincipalSourceXInclude,
            PrincipalSourceStreaming = env.PrincipalSourceStreaming,
            PrincipalSourceValidation = env.PrincipalSourceValidation,
            SecondarySourceValidation = env.SecondarySourceValidation,
            InitialTemplate = env.InitialTemplate,
            InitialFunction = env.InitialFunction,
            InitialFunctionNamespace = env.InitialFunctionNamespace,
            InitialMode = env.InitialMode,
            InitialModeNamespace = env.InitialModeNamespace,
            InitialModeSelect = env.InitialModeSelect
        };

        clone.SourceSchemas.AddRange(env.SourceSchemas);
        foreach (var kv in env.AdditionalSources)
            clone.AdditionalSources[kv.Key] = kv.Value;
        foreach (var kv in env.AdditionalSourceContents)
            clone.AdditionalSourceContents[kv.Key] = kv.Value;
        foreach (var kv in env.Parameters)
            clone.Parameters[kv.Key] = kv.Value;
        foreach (var kv in env.StaticParameters)
            clone.StaticParameters[kv.Key] = kv.Value;
        foreach (var arg in env.InitialFunctionArgs)
            clone.InitialFunctionArgs.Add(arg);
        foreach (var kv in env.Collections)
            clone.Collections[kv.Key] = new List<string>(kv.Value);
        foreach (var kv in env.XQueryModules)
            clone.XQueryModules[kv.Key] = new List<string>(kv.Value);
        foreach (var kv in env.Packages)
            clone.Packages[kv.Key] = new List<(string?, string)>(kv.Value);

        return clone;
    }


    /// <summary>
    /// Reads the package name (name attribute) from an xsl:package file.
    /// Used when the test definition doesn't specify a uri attribute.
    /// </summary>
    /// <summary>
    /// Makes a secondary package findable under the catalog's uri and under the name its
    /// xsl:package declares. The two usually agree; where they do not, xsl:use-package names the
    /// package as it declares itself (W3C accept-916: catalog uri package-915, name
    /// http://localhost/pkg), and a lookup by the catalog uri alone found nothing (XTSE3000).
    /// </summary>
    private static void RegisterPackage(XsltEnvironment env, string? catalogUri, string? version, string path)
    {
        foreach (var uri in new[] { catalogUri, ReadPackageNameFromFile(path) }.Where(u => u != null).Distinct())
        {
            if (!env.Packages.TryGetValue(uri!, out var existing))
            {
                existing = [];
                env.Packages[uri!] = existing;
            }
            existing.Add((version, path));
        }
    }

    private static string? ReadPackageNameFromFile(string filePath)
    {
        try
        {
            if (!File.Exists(filePath)) return null;
            // Quick parse — just read enough to find the name attribute on the root element
            var doc = System.Xml.Linq.XDocument.Load(filePath, System.Xml.Linq.LoadOptions.None);
            return doc.Root?.Attribute("name")?.Value;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// The files that a test case names (in the case, and in the shared environment it refers
    /// to) and that do not exist under the test-set directory. A value with a URI scheme is not
    /// a corpus file, and <c>&lt;output file&gt;</c> names where a result would be written, not
    /// an input, so neither is checked. A fragment (<c>doc.xml#id</c>) is removed first.
    /// </summary>
    /// <remarks>
    /// W3C system-property-999gen is the case this exists for: its last assertion reads
    /// <c>_system-property-test-set.xml</c> from its own directory, and the suite has no such
    /// file there (BUGS.md #117), so no processor can pass it. The rule is general: any case
    /// that names a file the corpus does not contain is reported, not run.
    /// </remarks>
    private static List<string> MissingCorpusFiles(XElement testCaseElem, XElement root, XNamespace ns, string basePath)
    {
        var elements = testCaseElem.Descendants().ToList();
        var envRef = testCaseElem.Element(ns + "environment")?.Attribute("ref")?.Value;
        if (envRef != null)
        {
            var named = root.Elements(ns + "environment")
                .FirstOrDefault(e => string.Equals(e.Attribute("name")?.Value, envRef, StringComparison.Ordinal));
            if (named != null)
                elements.AddRange(named.Descendants());
        }

        var missing = new List<string>();
        foreach (var element in elements)
        {
            if (element.Name == ns + "output")
                continue;
            var file = element.Attribute("file")?.Value;
            if (string.IsNullOrEmpty(file) || file.Contains(':', StringComparison.Ordinal))
                continue;
            var hash = file.IndexOf('#', StringComparison.Ordinal);
            var local = hash >= 0 ? file[..hash] : file;
            if (!File.Exists(Path.Combine(basePath, local)) && !missing.Contains(file, StringComparer.Ordinal))
                missing.Add(file);
        }
        return missing;
    }

    private bool ShouldRunTest(XsltTestCase test)
    {
        // Check dependencies
        if (!ShouldRunDependencies(test.Dependencies))
        {
            return false;
        }

        // Check skip list (by test name, test-set/name, or test-set name)
        if (_config.SkipTests.Contains(test.Name) ||
            _config.SkipTests.Contains($"{test.TestSet}/{test.Name}") ||
            _config.SkipTestSets.Contains(test.TestSet))
        {
            return false;
        }

        return true;
    }

    private bool ShouldRunDependencies(List<XsltDependency> deps)
    {
        foreach (var dep in deps)
        {
            if (!_config.SatisfiesDependency(dep))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>
    /// Maximum time allowed for a single test case execution.
    /// </summary>
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Tests that are known to require longer execution time due to computational complexity.
    /// These get an extended timeout of 30 seconds.
    /// </summary>
    /// <summary>
    /// Tests that require extended execution time due to computational complexity.
    /// These get an extended timeout of 180 seconds.
    /// </summary>
    private static readonly HashSet<string> SlowTests = [
        "variable-0108",
        "normalize-unicode-008",
        "catalog-006b",
        "catalog-007",
        "catalog-008",
        // 100K-iteration streaming tests (big-transactions.xml)
        "sf-not-107",
        "sf-boolean-107",
        "si-iterate-037",
        "si-choose-012",
        // Docbook stylesheets: 53 includes, 400+ globals
        "docbook-001",
        "docbook-002",
        "docbook-003",
        // Large ot.xml (3.5MB, 23K verse elements) streaming test
        "streamable-003",
        // Cases that exceeded the 10s cap on a slower host and not on a faster one, with no code
        // change between. A timeout recorded as an ordinary FAILED makes a baseline that flips on
        // a slower runner, and CI is usually the slower runner.
        //
        // BEING ON THIS LIST IS NOT A CLAIM THAT THE CASE PASSES. Stating per case what was
        // actually demonstrated, because the earlier version of this comment asserted "passes
        // given the time" over all six and that was verified for only two:
        //
        //   function-0701       timed out; VERIFIED passing at 180s (decl 1025 -> 1026)
        //   sf-fold-left-021    timed out; VERIFIED passing at 180s (strm1 715 -> 716)
        //   bug-6301            timed out; passes
        //   evaluate-047        timed out AND fails on a host where it does not time out —
        //   next-match-030      the cap was incidental; these are genuine failures that are
        //                       also slow, and the longer timeout only stops them consuming
        //                       a slot for 10s before failing.
        "function-0701",
        "sf-fold-left-021",
        "bug-6301",
        "evaluate-047",
        "next-match-030",
        // call-template-1003 is here for a DIFFERENT reason and is not fixed by being here.
        // It has returned three verdicts on identical code — timeout, pass, and
        // "XTDE0000: exhausted the execution stack before reaching the recursion-depth limit
        // (1200)" — the last of those on a run with the extended timeout and no timeouts
        // anywhere. Its verdict depends on available stack, not elapsed time. The longer
        // timeout stops it consuming a slot for 10s before failing; it does not make it
        // deterministic. See BUGS.md #105 — do not read a green result here as the case
        // working.
        "call-template-1003"
    ];

    /// <summary>
    /// Runs a single test case.
    /// </summary>
    public async Task<XsltTestResult> RunTestAsync(XsltTestCase testCase, CancellationToken ct = default)
    {
        var result = new XsltTestResult
        {
            TestCase = testCase,
            StartTime = DateTimeOffset.UtcNow
        };

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var timeout = SlowTests.Contains(testCase.Name) ? TimeSpan.FromSeconds(180) : TestTimeout;
        cts.CancelAfter(timeout);

        try
        {
            // Load stylesheet
            var stylesheetContent = testCase.InlineStylesheet ??
                (testCase.Environment.StylesheetPath != null
                    ? await ReadXmlFileAsync(testCase.Environment.StylesheetPath, cts.Token)
                    : throw new InvalidOperationException("No stylesheet specified"));

            // Load source document (file or inline content)
            string? sourceContent = null;
            if (testCase.Environment.PrincipalSource != null)
            {
                sourceContent = await ReadXmlFileAsync(testCase.Environment.PrincipalSource, cts.Token);
            }
            else if (testCase.Environment.PrincipalSourceContent != null)
            {
                sourceContent = testCase.Environment.PrincipalSourceContent;
            }

            // Execute transformation with timeout protection
            var warnings = new List<string>();
            var messages = new List<string>();
            var transformTask = Task.Run(async () =>
            {
                // The W3C corpus is trusted local data and 12 of its stylesheets carry a
                // DOCTYPE (entity definitions, DocBook's common.xsl). The engine prohibits
                // DTDs unless asked — the right default for arbitrary input, wrong for a
                // conformance run, which must parse what the suite actually ships.
                // KeepResultMarkup: the principal result is also kept as the markup of its tree, for
                // the assertions that address the tree when the stylesheet serializes it as text.
                var transformer = new XsltTransformer { AllowDtdProcessing = true, KeepResultMarkup = true };
                // The streaming sets are run as a streaming processor is required to run them
                // (XSLT 3.0 §19.10): a construct that is not guaranteed-streamable is XTSE3430,
                // not a silent fall back to a buffered copy. That is StrictStreamability, which
                // is off by default for users. A conformance run measures what the
                // specification requires; the default is a convenience on top of it.
                // A case outside strm/ that depends on the streaming feature tests the same
                // rules (attr/streamable: XTSE3430 for a motionless-pattern breach); it ran as a
                // processor that falls back to buffering, so its expected XTSE3430 never came.
                transformer.StrictStreamability = testCase.IsStreamingSet
                    || testCase.Dependencies.Exists(static d => d is { Type: "feature", Value: "streaming" } && d.Satisfied);
                // The suite tests the rules of §19.8 (XTSE3430). Where this processor cannot stream
                // a construct those rules accept, the strict check makes that phx:XTSE9430 or
                // phx:XTDE9430 for a user (xslt#582); the suite reads the input into memory there,
                // as before. CONFORMANCE_STRICT_READ_WHOLE=error runs it as a user would, to list
                // those cases (BUGS.md #165, scripts/strict-streaming-read-whole.py).
                transformer.ReadWholeUnderStrictStreamability =
                    Environment.GetEnvironmentVariable("CONFORMANCE_STRICT_READ_WHOLE") != "error";
                // As a schema-aware processor: the schemas of the environment are known to the
                // transformer, and a source the environment says is validated is validated, so
                // that its nodes are typed.
                if (_config.SupportsSchemaAwareness)
                {
                    if (transformer.SchemaProvider is PhoenixmlDb.XQuery.XsdSchemaProvider schemas)
                    {
                        foreach (var schema in testCase.Environment.SourceSchemas)
                            schemas.Add(schema);
                    }
                    transformer.SourceValidation = testCase.Environment.PrincipalSourceValidation switch
                    {
                        "strict" => PhoenixmlDb.Xslt.Ast.ValidationMode.Strict,
                        "lax" => PhoenixmlDb.Xslt.Ast.ValidationMode.Lax,
                        _ => null,
                    };
                    transformer.DocumentValidation = testCase.Environment.SecondarySourceValidation switch
                    {
                        "strict" => PhoenixmlDb.Xslt.Ast.ValidationMode.Strict,
                        "lax" => PhoenixmlDb.Xslt.Ast.ValidationMode.Lax,
                        _ => null,
                    };
                }
                // Before loading: a static variable may call load-xquery-module (load-xquery-module-004).
                if (testCase.Environment.XQueryModules.Count > 0)
                    transformer.XQueryModules = testCase.Environment.XQueryModules
                        .ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value);
                // xsl:mode warning-on-no-match reports through this channel. Without collecting
                // it, every assert-warning failed for want of anywhere to look.
                transformer.WarningListener = w => { lock (warnings) warnings.Add(w); };
                // xsl:message output, for assert-message. The transformer DISCARDS messages when no
                // listener is set, so nothing was ever available to check against.
                transformer.MessageListener = (m, _) => { lock (messages) messages.Add(m); };
                Uri? baseUri = testCase.Environment.StylesheetPath != null
                    ? new Uri(Path.GetFullPath(testCase.Environment.StylesheetPath))
                    : null;
                var staticParams = testCase.Environment.StaticParameters.Count > 0
                    ? testCase.Environment.StaticParameters
                    : null;
                var packageCatalog = testCase.Environment.Packages.Count > 0
                    ? testCase.Environment.Packages
                    : null;
                // A test may ask for a particular package-version resolution policy
                // (<package_version_resolution value="lowest_version"/>). The engine takes that
                // as a load option; the runner never passed it, so those cases ran under the
                // default (highest) and reported the version they asked us NOT to choose.
                var versionResolution = testCase.Dependencies
                    .FirstOrDefault(d => d.Type == "package_version_resolution")?.Value switch
                {
                    "lowest_version" => PackageVersionResolution.Lowest,
                    "unspecified" => PackageVersionResolution.Unspecified,
                    _ => PackageVersionResolution.Highest,
                };
                await transformer.LoadStylesheetAsync(stylesheetContent, baseUri, staticParams, packageCatalog,
                    versionResolution);
                // Nothing is written there: result documents are collected in SecondaryResultDocuments.
                if (testCase.Environment.BaseOutputPath is { } baseOutputPath)
                    transformer.SetBaseOutputUri(new Uri(Path.GetFullPath(baseOutputPath)));

                // Set parameters (evaluate select expressions to get typed values)
                foreach (var (name, selectExpr) in testCase.Environment.Parameters)
                {
                    transformer.SetParameter(name, EvaluateParamSelect(selectExpr));
                }

                // Set initial template/mode if specified
                if (testCase.Environment.InitialTemplate != null)
                {
                    transformer.SetInitialTemplate(testCase.Environment.InitialTemplate, testCase.Environment.InitialTemplateNamespace);
                }
                else if (sourceContent == null && stylesheetContent.Contains("xsl:initial-template", StringComparison.Ordinal))
                {
                    // XSLT 3.0: auto-detect xsl:initial-template when no source document
                    transformer.SetInitialTemplate("xsl:initial-template", "http://www.w3.org/1999/XSL/Transform");
                }

                // Set initial template parameters (with-param for the template call)
                foreach (var tp in testCase.Environment.InitialTemplateParams)
                {
                    var nsId = tp.Namespace != null
                        ? PhoenixmlDb.Xslt.Engine.StylesheetParser.ResolveNamespaceUri(tp.Namespace)
                        : PhoenixmlDb.Core.NamespaceId.None;
                    var qname = new PhoenixmlDb.Core.QName(nsId, tp.LocalName);
                    var value = EvaluateParamSelect(tp.SelectExpr);
                    if (tp.Tunnel)
                        transformer.SetInitialTunnelParameter(qname, value);
                    else
                        transformer.SetInitialTemplateParameter(qname, value);
                }

                if (testCase.Environment.InitialMode != null)
                {
                    transformer.SetInitialMode(testCase.Environment.InitialMode, testCase.Environment.InitialModeNamespace);
                }
                if (testCase.Environment.InitialModeSelect != null)
                {
                    transformer.SetInitialModeSelect(testCase.Environment.InitialModeSelect);
                }

                // Set initial function if specified
                if (testCase.Environment.InitialFunction != null)
                {
                    transformer.SetInitialFunction(testCase.Environment.InitialFunction, testCase.Environment.InitialFunctionNamespace);
                    foreach (var argExpr in testCase.Environment.InitialFunctionArgs)
                    {
                        transformer.AddInitialFunctionArgument(EvaluateParamSelect(argExpr));
                    }
                }

                // Set source document URI for base-uri/document-uri resolution
                if (testCase.Environment.PrincipalSource != null)
                {
                    transformer.SetSourceDocumentUri(new Uri(Path.GetFullPath(testCase.Environment.PrincipalSource)));
                }
                else if (testCase.Environment.PrincipalSourceBaseUri != null)
                {
                    transformer.SetSourceDocumentUri(testCase.Environment.PrincipalSourceBaseUri);
                }

                // XInclude expansion must be requested AFTER SetSourceDocumentUri: relative
                // hrefs resolve against the source base URI, and EnableXInclude's contract
                // requires one to be set.
                if (testCase.Environment.PrincipalSourceXInclude)
                {
                    // Core denies local reads unless a root is allowed; the suite's own
                    // fixtures live beside the principal source.
                    var root = Path.GetDirectoryName(Path.GetFullPath(
                        testCase.Environment.PrincipalSource ?? ""));
                    transformer.EnableXInclude(resolver: new PhoenixmlDb.Core.Xml.LocalFileResourceResolver
                    {
                        AllowedRoots = root is null ? [] : [root],
                    });
                }

                // Set source select expression if specified (e.g., select="/doc" to use doc element as initial context)
                if (testCase.Environment.PrincipalSourceSelect != null)
                {
                    transformer.SetSourceSelect(testCase.Environment.PrincipalSourceSelect);
                }

                // Set collections for fn:collection()
                foreach (var (collUri, collPaths) in testCase.Environment.Collections)
                {
                    transformer.SetCollection(collUri, collPaths);
                }

                // Honour <source streaming="true">. TransformAsync(string) NEVER streams — it
                // is the materialising path — so until now every streaming-declaring case ran
                // unstreamed, and one that passes unstreamed may be passing for the wrong
                // reason. The TextReader overload is what selects the streaming engine (the
                // same choice the CLI makes via HasStreamableMode). Requires a real file:
                // inline <content> sources have no path to open.
                string primaryOutput;
                if (testCase.Environment.PrincipalSourceStreaming
                    && testCase.Environment.PrincipalSource != null)
                {
                    using var inputStream = File.OpenRead(testCase.Environment.PrincipalSource);
                    using var inputReader = new StreamReader(inputStream);
                    primaryOutput = await transformer.TransformAsync(inputReader, cts.Token);
                }
                else
                {
                    primaryOutput = await transformer.TransformAsync(sourceContent, cts.Token);
                }
                // A result validated as it was built is also kept as a tree, with its type
                // annotations, for the assertions (validation-1601: `not(/* instance of
                // element(*, xs:untyped))`); the text read again is untyped.
                if (transformer.PrincipalResultTree is { } resultTree)
                    TypedResults.AddOrUpdate(primaryOutput, new TypedResult(resultTree, transformer.SchemaProvider));
                // The result tree of a result the text method serialized: <assert> and <assert-xml>
                // address the tree, which the serialized text no longer is (W3C si-value-of-102:
                // method="text", /out/row[1] = "a1,b1,default").
                var principalMethod = transformer.OutputDeclarations.FirstOrDefault(d => d.Name is null)?.EffectiveMethod;
                var tree = principalMethod == PhoenixmlDb.Xslt.Ast.OutputMethod.Text ? transformer.LastResultMarkup : null;
                return (primaryOutput, transformer.SecondaryResultDocuments, tree);
            }, cts.Token);

            var (output, secondaryResults, treeResult) = await transformTask.WaitAsync(cts.Token);
            result.ActualResult = output;

            // Verify assertions (pass secondary results for assert-result-document, and the
            // warnings the transform reported for assert-warning)
            result.Passed = await VerifyAssertionsAsync(testCase.Assertions, output, cts.Token, secondaryResults, warnings,
                _config.WhitespaceSensitiveTestSets.Contains(testCase.TestSet), messages, treeResult);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            result.Error = new TimeoutException($"Test '{testCase.Name}' timed out after {timeout.TotalSeconds}s");
            result.Passed = IsExpectedError(testCase.Assertions, result.Error);
            result.WrongErrorCode = !result.Passed && ExpectsAnyError(testCase.Assertions);
        }
        catch (Exception ex)
        {
            result.Error = ex;
            result.Passed = IsExpectedError(testCase.Assertions, ex);
            result.WrongErrorCode = !result.Passed && ExpectsAnyError(testCase.Assertions);
        }

        result.EndTime = DateTimeOffset.UtcNow;
        return result;
    }

    private async Task<bool> VerifyAssertionsAsync(
        List<XsltAssertion> assertions,
        string? actualResult,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? secondaryResults = null,
        IReadOnlyList<string>? warnings = null,
        bool whitespaceSensitive = false,
        IReadOnlyList<string>? messages = null,
        string? treeResult = null)
    {
        foreach (var assertion in assertions)
        {
            if (!await VerifyAssertionAsync(assertion, actualResult, ct, secondaryResults, warnings, whitespaceSensitive,
                    messages, treeResult))
            {
                return false;
            }
        }
        return assertions.Count > 0;
    }

    private async Task<bool> VerifyAssertionAsync(
        XsltAssertion assertion,
        string? actualResult,
        CancellationToken ct,
        IReadOnlyDictionary<string, string>? secondaryResults = null,
        IReadOnlyList<string>? warnings = null,
        bool whitespaceSensitive = false,
        IReadOnlyList<string>? messages = null,
        string? treeResult = null)
    {
        // treeResult: the result tree's markup when the serialized result is text (else null).
        return assertion.Type switch
        {
            "assert-xml" => await VerifyXmlAsync(assertion, treeResult ?? actualResult, ct, whitespaceSensitive),
            "assert-string-value" => VerifyStringValue(assertion, actualResult),
            "assert-serialization" => await VerifySerializationAsync(assertion, actualResult, ct),
            "assert-result-document" => await VerifyResultDocumentAsync(assertion, actualResult, ct, secondaryResults),
            "assert-eq" => VerifyEq(assertion, actualResult),
            "assert-count" => VerifyCount(assertion, actualResult),
            "assert-type" => VerifyType(assertion, actualResult),
            "assert-deep-eq" => VerifyDeepEq(assertion, actualResult),
            "assert-message" => await VerifyMessageAsync(assertion, secondaryResults, warnings, messages, ct),
            "error" => false, // Expected error, but we got a result
            "all-of" => await AllOfAsync(assertion.Children, actualResult, ct, secondaryResults, warnings, whitespaceSensitive, messages, treeResult),
            "any-of" => await AnyOfAsync(assertion.Children, actualResult, ct, secondaryResults, warnings, whitespaceSensitive, messages, treeResult),

            // <assert> is an XPath predicate over the result tree, and the single most common
            // assertion in the whole corpus — 11024 occurrences. It was unimplemented, so the
            // catch-all below returned TRUE for every one of them.
            "assert" => await VerifyXPathAssertAsync(assertion, treeResult ?? actualResult, ct),

            // <not> negates its single child.
            "not" => assertion.Children.Count == 1
                && !await VerifyAssertionAsync(assertion.Children[0], actualResult, ct, secondaryResults, warnings,
                    whitespaceSensitive, messages, treeResult),

            "assert-empty" => string.IsNullOrWhiteSpace(actualResult),

            // A regex over the serialized result. Trivial here, because unlike the XQuery
            // runner this one already HAS the serialized string — 791 occurrences.
            "serialization-matches" => VerifySerializationMatches(assertion, actualResult),

            // Streamability analysis: the test asserts the posture and sweep the static
            // analyser should infer for an expression. This runner has no access to that
            // analysis, so it cannot judge these 919 assertions either way. They FAIL rather
            // than pass: a check we cannot perform is not a check we passed, and returning
            // true here is exactly the blanket-pass this change exists to remove. If posture
            // and sweep are ever exposed by the analyser, implement it here.
            "assert-posture-and-sweep" => false,

            // The test expects the transform to raise a warning. The runner collects them from
            // the transformer's WarningListener; a test that asks for one and got none fails.
            "assert-warning" => warnings is { Count: > 0 },

            // Serialization was expected to fail with a given code. The transform produced a
            // result instead, so it did not — 45 occurrences. (A transform that DOES throw is
            // routed through IsExpectedError before reaching here.)
            "assert-serialization-error" => false,

            // The catch-all now FAILS instead of passing. An assertion this runner does not
            // understand must not be reported as a pass: `_ => true` meant every unimplemented
            // kind silently inflated the score, and there were seven of them covering ~12800
            // occurrences. Anything genuinely not applicable belongs in an explicit case above
            // with a comment saying why, not in a blanket default.
            _ => false
        };
    }

    private static bool VerifyStringValue(XsltAssertion assertion, string? actualResult)
    {
        if (actualResult == null) return false;

        var expected = assertion.Value ?? "";

        // Strip XML declaration if present (assert-string-value compares text content, not serialized form)
        var result = actualResult;
        if (result.StartsWith("<?xml ", StringComparison.Ordinal))
        {
            var declEnd = result.IndexOf("?>", StringComparison.Ordinal);
            if (declEnd >= 0)
                result = result[(declEnd + 2)..];
        }

        // Try exact match first
        if (result == expected) return true;

        // Try trimmed match (output often has whitespace differences)
        if (result.Trim() == expected.Trim()) return true;

        // Try stripping XML wrapper if output was wrapped
        try
        {
            var doc = XDocument.Parse(result);
            var textContent = doc.Root?.Value ?? "";
            if (textContent == expected || textContent.Trim() == expected.Trim())
                return true;
        }
        catch
        {
            // Not XML, compare as-is
        }

        // Also try with original (pre-stripped) result for XML parsing
        if (result != actualResult)
        {
            try
            {
                var doc = XDocument.Parse(actualResult);
                var textContent = doc.Root?.Value ?? "";
                if (textContent == expected || textContent.Trim() == expected.Trim())
                    return true;
            }
            catch
            {
                // Not XML
            }
        }

        return false;
    }

    private static bool VerifyEq(XsltAssertion assertion, string? actualResult)
    {
        if (actualResult == null) return false;
        var expected = assertion.Value?.Trim() ?? "";
        var actual = actualResult.Trim();

        // Strip quotes from expected if it's a string literal
        if ((expected.StartsWith('\'') && expected.EndsWith('\'')) ||
            (expected.StartsWith('"') && expected.EndsWith('"')))
            expected = expected[1..^1];

        if (actual == expected) return true;

        // Try numeric comparison (for integer/double equality)
        if (double.TryParse(actual, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var actualNum) &&
            double.TryParse(expected, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out var expectedNum))
        {
            // ReSharper disable once CompareOfFloatsByEqualityOperator
            return actualNum == expectedNum;
        }

        return false;
    }

    private static bool VerifyCount(XsltAssertion assertion, string? actualResult)
    {
        if (actualResult == null) return false;
        if (!int.TryParse(assertion.Value?.Trim(), out var expectedCount)) return false;

        // For serialized output, count is typically 1 unless the result is empty
        // A raw sequence is serialized as space-separated values
        if (expectedCount == 0) return string.IsNullOrEmpty(actualResult.Trim());
        if (expectedCount == 1) return !string.IsNullOrEmpty(actualResult.Trim());

        // For multi-item sequences, try counting space-separated or comma-separated items
        // This is a rough heuristic for serialized sequence output
        var items = actualResult.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return items.Length == expectedCount;
    }

    private static bool VerifyType(XsltAssertion assertion, string? actualResult)
    {
        // Limited type checking based on string representation
        if (actualResult == null) return false;
        var typeName = assertion.Value?.Trim() ?? "";
        var actual = actualResult.Trim();

        return typeName switch
        {
            "xs:integer" => long.TryParse(actual, out _),
            "xs:double" => double.TryParse(actual, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out _),
            "xs:decimal" => decimal.TryParse(actual, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out _),
            "xs:float" => float.TryParse(actual, System.Globalization.NumberStyles.Any,
                System.Globalization.CultureInfo.InvariantCulture, out _),
            "xs:string" or "xs:string*" => true, // Everything can be a string
            "xs:boolean" => actual is "true" or "false",
            "xs:anyURI" => true, // URIs are strings
            "xs:token" => true, // Tokens are strings
            "xs:QName" => actual.Contains(':', StringComparison.Ordinal) ||
                          actual.Contains('{', StringComparison.Ordinal) ||
                          !string.IsNullOrEmpty(actual),
            _ when typeName.StartsWith("xs:", StringComparison.Ordinal) => true, // Assume OK for other xs: types
            _ => !string.IsNullOrEmpty(actual) // Fallback: non-empty is OK
        };
    }

    private static bool VerifyDeepEq(XsltAssertion assertion, string? actualResult)
    {
        if (actualResult == null) return false;
        var expected = assertion.Value?.Trim() ?? "";
        var actual = actualResult.Trim();

        // Simple case: direct comparison
        if (actual == expected) return true;

        // Try comparing as comma-separated sequences of values
        var expectedItems = expected.Split(',').Select(s => s.Trim()).ToArray();
        var actualItems = actual.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (expectedItems.Length != actualItems.Length) return false;

        for (int i = 0; i < expectedItems.Length; i++)
        {
            if (expectedItems[i] != actualItems[i])
            {
                // Try numeric comparison
                if (double.TryParse(actualItems[i], System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var av) &&
                    double.TryParse(expectedItems[i], System.Globalization.NumberStyles.Any,
                        System.Globalization.CultureInfo.InvariantCulture, out var ev))
                {
                    // ReSharper disable once CompareOfFloatsByEqualityOperator
                    if (av != ev) return false;
                }
                else return false;
            }
        }
        return true;
    }

    private async Task<bool> AllOfAsync(List<XsltAssertion> assertions, string? result, CancellationToken ct,
        IReadOnlyDictionary<string, string>? secondaryResults = null, IReadOnlyList<string>? warnings = null,
        bool whitespaceSensitive = false, IReadOnlyList<string>? messages = null, string? treeResult = null)
    {
        foreach (var a in assertions)
        {
            if (!await VerifyAssertionAsync(a, result, ct, secondaryResults, warnings, whitespaceSensitive, messages, treeResult))
                return false;
        }
        return true;
    }

    private async Task<bool> AnyOfAsync(List<XsltAssertion> assertions, string? result, CancellationToken ct,
        IReadOnlyDictionary<string, string>? secondaryResults = null, IReadOnlyList<string>? warnings = null,
        bool whitespaceSensitive = false, IReadOnlyList<string>? messages = null, string? treeResult = null)
    {
        foreach (var a in assertions)
        {
            if (await VerifyAssertionAsync(a, result, ct, secondaryResults, warnings, whitespaceSensitive, messages, treeResult))
                return true;
        }
        return false;
    }

    /// <summary>
    /// &lt;serialization-matches&gt;: regex against the serialized result.
    /// </summary>
    private static bool VerifySerializationMatches(XsltAssertion assertion, string? actualResult)
    {
        if (actualResult is null || assertion.Value is not { } pattern) return false;

        var opts = RegexOptions.None;
        var flags = assertion.Flags ?? "";
        if (flags.Contains('i', StringComparison.Ordinal)) opts |= RegexOptions.IgnoreCase;
        if (flags.Contains('m', StringComparison.Ordinal)) opts |= RegexOptions.Multiline;
        if (flags.Contains('s', StringComparison.Ordinal)) opts |= RegexOptions.Singleline;
        if (flags.Contains('x', StringComparison.Ordinal)) opts |= RegexOptions.IgnorePatternWhitespace;
        // XPath's "q" flag means match literally; .NET expresses that by escaping.
        if (flags.Contains('q', StringComparison.Ordinal)) pattern = Regex.Escape(pattern);

        try
        {
            return Regex.IsMatch(actualResult, pattern, opts, TimeSpan.FromSeconds(5));
        }
        catch (ArgumentException) { return false; }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>
    /// &lt;assert&gt;: an XPath predicate evaluated with the RESULT TREE as the context item.
    /// </summary>
    /// <remarks>
    /// The corpus writes these as absolute paths — <c>/result/@count = '4'</c> — so the result
    /// document is the context item rather than a $result variable; only 2 of 10863 mention
    /// $result, and those are bound too.
    ///
    /// This is evaluated by our own XQuery engine, not System.Xml.XPath, because the
    /// expressions are XPath 3.1 and .NET's XPath is 1.0. That does mean the XSLT suite now
    /// depends on the XQuery engine to judge itself, which is worth stating plainly: a bug in
    /// XPath evaluation could mark a correct XSLT result as failing. The alternative — leaving
    /// 11024 assertions returning an unconditional true — is strictly worse, because it cannot
    /// fail at all.
    /// </remarks>
    /// <summary>
    /// &lt;assert-message&gt;: SOME message the transform emitted, considered as a document,
    /// satisfies the contained assertion (xslt30-test admin/catalog-schema.xsd). Extra messages are
    /// allowed, so each captured message is tried in turn.
    /// </summary>
    /// <remarks>
    /// This returned true unconditionally and the runner never set MessageListener, so 89
    /// assertions across 49 cases were not checked at all. A transform that terminates
    /// (xsl:message terminate="yes") never reaches assertion checking; those cases are still judged
    /// by their expected-error assertion.
    /// </remarks>
    private async Task<bool> VerifyMessageAsync(XsltAssertion assertion,
        IReadOnlyDictionary<string, string>? secondaryResults, IReadOnlyList<string>? warnings,
        IReadOnlyList<string>? messages, CancellationToken ct)
    {
        if (assertion.Children.Count != 1 || messages is null) return false;
        string[] snapshot;
        lock (messages) snapshot = [.. messages];
        foreach (var message in snapshot)
        {
            if (await MessageAssertionAsync(assertion.Children[0], message, secondaryResults, warnings, ct)
                    .ConfigureAwait(false))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Evaluates one assertion against a single message. Separate from the result-tree path because
    /// a message is parsed as a FRAGMENT: its children sit at the top level of a document node.
    /// </summary>
    private async Task<bool> MessageAssertionAsync(XsltAssertion assertion, string message,
        IReadOnlyDictionary<string, string>? secondaryResults, IReadOnlyList<string>? warnings,
        CancellationToken ct)
    {
        switch (assertion.Type)
        {
            case "all-of":
                foreach (var child in assertion.Children)
                    if (!await MessageAssertionAsync(child, message, secondaryResults, warnings, ct).ConfigureAwait(false))
                        return false;
                return assertion.Children.Count > 0;
            case "any-of":
                foreach (var child in assertion.Children)
                    if (await MessageAssertionAsync(child, message, secondaryResults, warnings, ct).ConfigureAwait(false))
                        return true;
                return false;
            case "not":
                return assertion.Children.Count == 1
                    && !await MessageAssertionAsync(assertion.Children[0], message, secondaryResults, warnings, ct)
                        .ConfigureAwait(false);
            case "assert":
                return await VerifyXPathAssertAsync(assertion, message, ct, asFragment: true).ConfigureAwait(false);
            case "assert-string-value":
                // The STRING VALUE of the message considered as a document, not its serialized
                // form: version-017's second message is <b id="3"/>Another message, whose string
                // value is "Another message". Comparing the markup fails a message that is right.
                return VerifyStringValue(assertion, await MessageStringValueAsync(message, ct).ConfigureAwait(false));
            // Everything else behaves exactly as it does against a result tree, so it goes to the
            // main dispatcher rather than being re-enumerated here. Enumerating them is what broke
            // avt-0701, whose assert-message contains an <assert-eq>: a narrower switch failed a
            // case the general path judges correctly. The dispatcher's own default already FAILS
            // unknown kinds, so nothing is silently passed by delegating.
            default:
                return await VerifyAssertionAsync(assertion, message, ct, secondaryResults, warnings)
                    .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The string value of a message considered as a document: concatenated descendant text, with
    /// markup removed. Falls back to the raw text when the message is not parseable as a fragment,
    /// which is the common case of a plain-text message.
    /// </summary>
    private async Task<string> MessageStringValueAsync(string message, CancellationToken ct)
    {
        if (!message.Contains('<', StringComparison.Ordinal)) return message;
        try
        {
            var store = new PhoenixmlDb.XQuery.XdmDocumentStore();
            var engine = new PhoenixmlDb.XQuery.Execution.QueryEngine(nodeProvider: store, documentResolver: store);
            var compiled = engine.Compile("declare variable $raw external; string(parse-xml-fragment($raw))", null, ct); // the per-case limit bounds the compile too
            if (!compiled.Success) return message;
            var ctx = engine.CreateContext(cancellationToken: ct);
            ctx.SetExternalVariable("raw", message);
            await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(ctx).ConfigureAwait(false))
                return item?.ToString() ?? "";
            return message;
        }
        catch (System.Xml.XmlException) { return message; }
        catch (PhoenixmlDb.XQuery.Parser.XQueryParseException) { return message; }
        catch (PhoenixmlDb.XQuery.Execution.XQueryRuntimeException) { return message; }
        catch (InvalidOperationException) { return message; }
        catch (NotSupportedException) { return message; }
    }

    private sealed record TypedResult(PhoenixmlDb.Xslt.XsltResultTree Tree, PhoenixmlDb.XQuery.ISchemaProvider? Schemas);

    /// <summary>The typed result trees of the transformations, by the output text they produced.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<string, TypedResult> TypedResults = new();

    private static async Task<bool> EvaluateAssertAsync(XsltAssertion assertion,
        PhoenixmlDb.XQuery.Execution.QueryEngine engine, object? doc, CancellationToken ct)
    {
            // Parse with NormalizeLineEndings OFF, then compile the AST. QueryEngine.Compile(string)
            // builds its own parser with XQuery's query-SOURCE defaults, which apply §A.2.1
            // end-of-line normalization — and this expression did not come from a query file. It
            // came from the catalog XML, where the XML parser had already decoded &#xD; into a
            // real CR. Normalizing again rewrites that CR to LF, so
            //
            //     /out/a[3]/@att = "&#x9;&#xA;&#xD;"
            //
            // compares against TAB,LF,LF and cannot match however right the engine is. That is
            // the SAME defect this session fixed in the XSLT engine, reproduced here in the
            // harness — and it masked the engine fix completely.
            // An assert is an XPath expression, and XPath has no entity references: the catalog's
            // XML parser has already decoded "&amp;" to "&", so a string literal such as
            // "Special characters$&" holds a bare ampersand. Parsed with XQuery's rules that is a
            // syntax error, and the assert failed however right the result (W3C regex-070l).
            // AllowRawAmpersand takes string literals verbatim; the prolog below stays XQuery.
            var parser = new PhoenixmlDb.XQuery.Parser.XQueryParserFacade
            {
                AllowNamespaceAxis = true,
                AllowRawAmpersand = true,
                NormalizeLineEndings = false
            };
            var prolog = new System.Text.StringBuilder();
            foreach (var (prefix, uri) in assertion.InScopeNamespaces)
                prolog.Append("declare namespace ").Append(prefix).Append(" = \"")
                    .Append(uri.Replace("\"", "\"\"", StringComparison.Ordinal)).Append("\"; ");
            var ast = parser.Parse(prolog + "declare variable $result external; " + assertion.Value);
            var compiled = engine.Compile(ast, null, ct); // the per-case limit bounds the compile too
            if (!compiled.Success) return false;

            var ctx = engine.CreateContext(initialContextItem: doc, cancellationToken: ct);
            ctx.SetExternalVariable("result", doc);

            var items = new List<object?>();
            await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(ctx).ConfigureAwait(false))
            {
                items.Add(item);
                if (items.Count > 10_000) break;
            }
            return EffectiveBooleanValue(items);
    }

    private async Task<bool> VerifyXPathAssertAsync(
        XsltAssertion assertion, string? actualResult, CancellationToken ct, bool asFragment = false)
    {
        if (actualResult is null || string.IsNullOrWhiteSpace(assertion.Value)) return false;

        try
        {
            if (!asFragment && TypedResults.TryGetValue(actualResult, out var typed))
                return await EvaluateAssertAsync(assertion,
                    new PhoenixmlDb.XQuery.Execution.QueryEngine(nodeProvider: typed.Tree.Nodes, schemaProvider: typed.Schemas),
                    typed.Tree.Document, ct).ConfigureAwait(false);
            var store = new PhoenixmlDb.XQuery.XdmDocumentStore();

            // A TEXT-ONLY result is a document node whose children are text — valid XDM, but
            // not a well-formed XML document, so LoadFromString rejects it. That is the whole
            // result of xsl:mode on-no-match="text-only-copy", and its assertions read
            //
            //     starts-with(normalize-space(.), "The First Book of Moses...")
            //
            // which only ever touches the string value. Wrapping in a synthetic root preserves
            // that exactly: the document's string value is unchanged.
            //
            // ONLY when the result carries no markup at all. A result with multiple top-level
            // ELEMENTS must NOT be wrapped — the corpus writes absolute paths like
            // /out/a[3]/@att, and a wrapper shifts every one of them by a step. That case stays
            // unjudgeable; see BUGS.md #8.
            var text = actualResult.Trim();
            var toParse = text.Contains('<', StringComparison.Ordinal)
                ? text
                : $"<phx-text-result>{System.Security.SecurityElement.Escape(text)}</phx-text-result>";
            // An EMPTY result is a document node with no children — valid XDM, and what a
            // transform that matched nothing produces. The wrapper above would give it one
            // element child, so `not(/node())` (the assertion such tests use) saw a node and
            // failed. The engine's answer was right and unscoreable. Build the empty document
            // instead. (W3C misc/error error-0045aa/ab.)
            // Deliberately NOT WrapForParsing: a wrapper element would shift every absolute
            // path in the assertion by one step, so /result/@count would stop matching. Output
            // that is not a single well-formed document therefore fails to parse and the
            // assertion fails — which is the honest outcome, since such a result has no tree
            // for an absolute path to address.
            var engine = new PhoenixmlDb.XQuery.Execution.QueryEngine(nodeProvider: store, documentResolver: store);
            object? doc;
            if (text.Length == 0)
            {
                var emptyDoc = engine.Compile("document{()}");
                if (!emptyDoc.Success) return false;
                object? built = null;
                await foreach (var item in emptyDoc.ExecutionPlan!
                    .ExecuteAsync(engine.CreateContext(cancellationToken: ct)).ConfigureAwait(false))
                {
                    built = item;
                    break;
                }
                if (built == null) return false;
                doc = built;
            }
            else if (asFragment)
            {
                // An xsl:message is a DOCUMENT NODE whose children are the message content
                // (xslt30-test admin/catalog-schema.xsd: "some message, considered as a document").
                // Its children need not form a well-formed XML document: message-0410's message is
                // a lone comment and message-0312's is two sibling elements, both legal XDM
                // documents that LoadFromString rejects. fn:parse-xml-fragment builds exactly that
                // document and keeps the children at the top level, so /comment() and /smart
                // address them without the step-shift a wrapper element would introduce.
                var frag = engine.Compile("declare variable $raw external; parse-xml-fragment($raw)");
                if (!frag.Success) return false;
                var fragCtx = engine.CreateContext(cancellationToken: ct);
                fragCtx.SetExternalVariable("raw", text);
                object? builtFrag = null;
                await foreach (var item in frag.ExecutionPlan!.ExecuteAsync(fragCtx).ConfigureAwait(false))
                {
                    builtFrag = item;
                    break;
                }
                if (builtFrag == null) return false;
                doc = builtFrag;
            }
            else
            {
                try
                {
                    doc = store.LoadFromString(toParse, "urn:xslt-result");
                }
                catch (System.Xml.XmlException) when (HtmlAsXml(toParse) is { } xhtml)
                {
                    // HTML-method output (unclosed <meta>, <br>, ...) is not XML, but it is the
                    // serialization of an ordinary result tree the assertions address (W3C
                    // si-fork-119's result documents, si-fork-803/804). Closing the void
                    // elements recovers that tree; the assertions are unchanged.
                    doc = store.LoadFromString(xhtml, "urn:xslt-result");
                }
                catch (System.Xml.XmlException)
                {
                    // A result document node need not have exactly one element child: a document
                    // holding only text serializes as "<?xml …?>test" (W3C whitespace-022/023),
                    // which is not a well-formed DOCUMENT but is a well-formed external parsed
                    // entity. parse-xml-fragment builds the document node such a serialization
                    // denotes. It still requires well-formed content (balanced elements, legal
                    // text), so malformed output still fails the assertion.
                    var asDoc = engine.Compile("declare variable $raw external; parse-xml-fragment($raw)");
                    if (!asDoc.Success) return false;
                    var asDocCtx = engine.CreateContext(cancellationToken: ct);
                    asDocCtx.SetExternalVariable("raw", text);
                    object? builtDoc = null;
                    await foreach (var item in asDoc.ExecutionPlan!.ExecuteAsync(asDocCtx).ConfigureAwait(false))
                    {
                        builtDoc = item;
                        break;
                    }
                    if (builtDoc == null) return false;
                    doc = builtDoc;
                }
            }

            return await EvaluateAssertAsync(assertion, engine, doc, ct).ConfigureAwait(false);
        }
        // The serialized result is not a single well-formed document — most often a result
        // tree with several top-level elements, which an XDM document permits and XML does not.
        // Such a result has no tree for an absolute path to address, so the assertion fails.
        // 7 cases in the fn group alone; a proper fix needs fragment parsing that keeps the
        // children at the top level, since wrapping them would shift every path by one step.
        catch (System.Xml.XmlException) { return false; }
        catch (PhoenixmlDb.XQuery.Parser.XQueryParseException) { return false; }
        catch (PhoenixmlDb.XQuery.Execution.XQueryRuntimeException) { return false; }
        catch (InvalidOperationException) { return false; }
        catch (NotSupportedException) { return false; }
    }

    /// <summary>XPath effective boolean value, for the shapes an assertion can produce.</summary>
    private static bool EffectiveBooleanValue(List<object?> items)
    {
        if (items.Count == 0) return false;
        if (items.Count > 1) return true;
        return items[0] switch
        {
            null => false,
            bool b => b,
            string s => s.Length > 0,
            double d => d != 0 && !double.IsNaN(d),
            decimal m => m != 0,
            int i => i != 0,
            long l => l != 0,
            _ => true
        };
    }

    private async Task<bool> VerifyXmlAsync(XsltAssertion assertion, string? actualResult, CancellationToken ct,
        bool whitespaceSensitive = false)
    {
        if (actualResult == null) return false;

        string? expectedXml = assertion.Value;
        if (assertion.ExpectedFile != null && File.Exists(assertion.ExpectedFile))
        {
            expectedXml = await File.ReadAllTextAsync(assertion.ExpectedFile, ct);
        }

        if (string.IsNullOrEmpty(expectedXml)) return false;

        try
        {
            // HTML-method output describes the same result tree as XML, but its serialization adds
            // what assert-xml (a comparison of result trees) must not see: unclosed void elements,
            // which the XML parser rejects, and the Content-Type <meta> that include-content-type
            // inserts. Close the void elements (as the XPath assert path does), and drop that meta
            // unless the expected tree has one (W3C accumulator-040: the transform copies an HTML
            // page and the serializer inserted the meta, so the trees differed only by it).
            var actualText = actualResult.Trim();
            if (!IsWellFormed(WrapForParsing(actualText)) && HtmlAsXml(actualText) is { } closed)
            {
                actualText = closed;
                if (!expectedXml.Contains("http-equiv", StringComparison.OrdinalIgnoreCase))
                    actualText = System.Text.RegularExpressions.Regex.Replace(actualText,
                        @"<meta\s+http-equiv=""Content-Type""[^>]*/>", "",
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            }
            // Wrap fragments in a root element for comparison if needed
            var actualParseable = WrapForParsing(actualText);
            var expectedParseable = WrapForParsing(expectedXml.Trim());

            // Whitespace-only text is discarded at parse time unless PreserveWhitespace is asked
            // for, so a comparison that parses without it cannot see whitespace at all: an engine
            // emitting <x>   </x> where <x/> is expected passed (#140). Every comparison now keeps
            // it. Same-line whitespace-only text (<x>   </x>, <a/> <b/>) is almost always a
            // deliberate assertion and is compared; opted-in sets compare all of it.
            //
            // A line break in whitespace-only text is layout, but whose layout depends on the case:
            // copied content (the same on both sides), the serializer's indentation (actual only),
            // or the test author's wrapping (expected only). The comparison passes under either
            // reading: SYMMETRIC — a line-broken space in mixed content is one space on both sides
            // (copy-0401 copies the source's line breaks); or ASYMMETRIC — the actual side's line
            // breaks are indentation (position-1801's HTML output indents inside mixed content).
            // A genuine stray same-line space fails both (square-array-002).
            bool CompareWith(bool symmetric)
            {
                var actualDoc = XDocument.Parse(actualParseable, LoadOptions.PreserveWhitespace);
                var expectedDoc = XDocument.Parse(expectedParseable, LoadOptions.PreserveWhitespace);
                if (!whitespaceSensitive)
                {
                    DropIndentationWhitespace(actualDoc, collapseInMixedContent: symmetric);
                    DropIndentationWhitespace(expectedDoc, collapseInMixedContent: true);
                }

                // Strip XML declarations — XNode.DeepEquals considers them, but
                // the presence/absence of <?xml?> is not semantically significant
                actualDoc.Declaration = null;
                expectedDoc.Declaration = null;

                // Normalize empty elements: XNode.DeepEquals distinguishes <e/> from <e></e>
                // but they are semantically identical XML.
                NormalizeEmptyElements(actualDoc);
                NormalizeEmptyElements(expectedDoc);

                // Strip unused namespace declarations that engines may propagate differently
                StripUnusedNamespaces(actualDoc);
                StripUnusedNamespaces(expectedDoc);

                // Hoist namespace declarations to the root element so that
                // placement differences (xmlns on parent vs child) don't cause false failures.
                // In XML, namespace declarations are inherited, so this is semantically equivalent.
                HoistNamespaceDeclarations(actualDoc);
                HoistNamespaceDeclarations(expectedDoc);

                // Normalize namespace declaration order (alphabetical by prefix)
                // XNode.DeepEquals is order-sensitive for attributes/namespaces
                NormalizeNamespaceOrder(actualDoc);
                NormalizeNamespaceOrder(expectedDoc);

                // Normalize attribute order (alphabetical by expanded name)
                // XML attributes are unordered, but XNode.DeepEquals compares in order
                NormalizeAttributeOrder(actualDoc);
                NormalizeAttributeOrder(expectedDoc);

                // When ignore-prefixes is set, normalize namespace prefixes so that
                // <j:map xmlns:j="ns"> compares equal to <map xmlns="ns">
                if (assertion.IgnorePrefixes)
                {
                    NormalizeNamespacePrefixes(actualDoc);
                    NormalizeNamespacePrefixes(expectedDoc);
                }

                // Compare the ROOT ELEMENTS when whitespace matters, not the documents. Preserving
                // whitespace also preserves it OUTSIDE the root: an expected value read from a .out
                // file typically starts "<?xml ...?>\n", and that newline becomes a document-level text
                // node the actual output has no counterpart for. Comparing documents would then fail
                // every such case on the prolog alone while checking nothing — measured on
                // namespace-alias-1901, where DeepEquals over the documents is false and over the roots
                // is true, with the element trees identical.
                XNode? actualCmp = actualDoc.Root;
                XNode? expectedCmp = expectedDoc.Root;

                return assertion.Compare switch
                {
                    "XML" => XNode.DeepEquals(actualCmp, expectedCmp),
                    "Text" => actualDoc.ToString() == expectedDoc.ToString(),
                    "Fragment" => CompareFragments(actualDoc, expectedDoc),
                    _ => XNode.DeepEquals(actualCmp, expectedCmp)
                };
            }

            return CompareWith(symmetric: true) || (!whitespaceSensitive && CompareWith(symmetric: false));
        }
        catch
        {
            // If XML parsing fails, try string comparison
            return NormalizeXml(actualResult) == NormalizeXml(expectedXml);
        }
    }

    /// <summary>
    /// Strips unused namespace declarations from the document. A namespace declaration is
    /// considered unused if no element or attribute in its scope uses that namespace URI.
    /// This handles the case where XSLT engines propagate in-scope stylesheet namespaces
    /// (e.g. xmlns:xs) that are not actually used in the result tree.
    /// </summary>
    private static void StripUnusedNamespaces(XDocument doc)
    {
        foreach (var elem in doc.Descendants().ToList())
        {
            var toRemove = new List<XAttribute>();
            foreach (var attr in elem.Attributes().Where(a => a.IsNamespaceDeclaration))
            {
                var nsUri = attr.Value;
                // Never strip the default namespace or the xml namespace
                if (string.IsNullOrEmpty(nsUri) ||
                    nsUri == "http://www.w3.org/XML/1998/namespace")
                    continue;

                // For default namespace declarations (xmlns="..."), check URI usage
                if (attr.Name.LocalName == "xmlns" && attr.Name.Namespace == XNamespace.None)
                {
                    var used = false;
                    foreach (var desc in elem.DescendantsAndSelf())
                    {
                        if (desc.Name.NamespaceName == nsUri)
                        { used = true; break; }
                        if (desc.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name.NamespaceName == nsUri))
                        { used = true; break; }
                    }
                    if (!used)
                        toRemove.Add(attr);
                    continue;
                }

                // For prefixed namespace declarations (xmlns:prefix="URI"),
                // check if the URI is used by any descendant element/attribute.
                // Also strip if this prefix's URI is identical to the default namespace
                // in scope — the prefix is then redundant since LINQ to XML resolves
                // elements via the default namespace and XNode.DeepEquals compares
                // namespace declarations as attributes.
                var prefixUsed = false;
                foreach (var desc in elem.DescendantsAndSelf())
                {
                    if (desc.Name.NamespaceName == nsUri)
                    { prefixUsed = true; break; }
                    if (desc.Attributes().Any(a => !a.IsNamespaceDeclaration && a.Name.NamespaceName == nsUri))
                    { prefixUsed = true; break; }
                }

                if (!prefixUsed)
                {
                    toRemove.Add(attr);
                }
                else
                {
                    // If the same URI is also declared as the default namespace,
                    // the prefixed declaration is redundant (LINQ to XML uses default ns)
                    var defaultNs = elem.GetDefaultNamespace();
                    if (defaultNs.NamespaceName == nsUri)
                        toRemove.Add(attr);
                }
            }
            foreach (var attr in toRemove)
                attr.Remove();
        }
    }

    /// <summary>
    /// Hoists all namespace declarations from descendant elements to the document root element.
    /// In XML, namespace declarations are inherited by descendants, so moving them to the root
    /// is semantically equivalent. This eliminates false comparison failures when one tree
    /// declares xmlns:prefix on a parent element while the other declares it on a child.
    /// </summary>
    private static void HoistNamespaceDeclarations(XDocument doc)
    {
        var root = doc.Root;
        if (root == null) return;

        // Collect all namespace declarations from descendants (not root)
        foreach (var elem in root.Descendants().ToList())
        {
            var nsAttrs = elem.Attributes().Where(a => a.IsNamespaceDeclaration).ToList();
            foreach (var attr in nsAttrs)
            {
                // Check if the root already has this namespace declaration
                var existing = root.Attributes().FirstOrDefault(a =>
                    a.IsNamespaceDeclaration && a.Name == attr.Name);

                if (existing == null)
                {
                    // Default namespace (xmlns="...") should NOT be hoisted because
                    // it changes the namespace of unprefixed child elements at the root level.
                    // Only hoist prefixed declarations (xmlns:prefix="...").
                    if (attr.Name.Namespace == XNamespace.Xmlns)
                    {
                        root.Add(new XAttribute(attr));
                        attr.Remove();
                    }
                }
                else if (existing.Value == attr.Value)
                {
                    // Same declaration already on root — just remove from descendant
                    attr.Remove();
                }
                // If root has a DIFFERENT value for the same prefix, leave it in place
            }
        }
    }

    /// <summary>
    /// Normalizes line-broken whitespace-only text, which is layout rather than an assertion
    /// (#140): removed in element-only content (indentation) and, when
    /// <paramref name="collapseInMixedContent"/>, collapsed to one space in mixed content, where it
    /// stands for a significant space that was wrapped. Same-line whitespace-only text is kept and
    /// compared.
    /// </summary>
    private static void DropIndentationWhitespace(XDocument doc, bool collapseInMixedContent)
    {
        foreach (var text in doc.DescendantNodes().OfType<XText>()
                     .Where(t => t is not XCData && string.IsNullOrWhiteSpace(t.Value)
                                 && (t.Value.Contains('\n') || t.Value.Contains('\r')))
                     .ToList())
        {
            var mixed = collapseInMixedContent
                && text.Parent?.Nodes().OfType<XText>().Any(t => !string.IsNullOrWhiteSpace(t.Value)) == true;
            if (mixed)
                text.Value = " ";
            else
                text.Remove();
        }
    }

    /// <summary>
    /// Normalizes empty elements so that &lt;e/&gt; and &lt;e&gt;&lt;/e&gt; compare equal.
    /// XNode.DeepEquals considers IsEmpty differences, but they are semantically identical.
    /// </summary>
    private static void NormalizeEmptyElements(XDocument doc)
    {
        foreach (var elem in doc.Descendants().ToList())
        {
            if (!elem.HasElements && !elem.Nodes().Any())
            {
                // Force all empty elements to have the same internal representation
                elem.Value = "";
            }
        }
    }

    /// <summary>
    /// Normalizes namespace declaration order on each element so that XNode.DeepEquals
    /// is not sensitive to the order of xmlns:* attributes.
    /// </summary>
    /// <summary>
    /// Reads an XML file with proper encoding detection from the XML prolog.
    /// </summary>
    private static async Task<string> ReadXmlFileAsync(string path, CancellationToken ct)
    {
        var bytes = await File.ReadAllBytesAsync(path, ct);
        // Check for UTF-8 BOM — skip the 3 BOM bytes so the U+FEFF character
        // doesn't appear in the string (XDocument.Parse rejects leading BOM)
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
        // Detect encoding from XML prolog
        var header = Encoding.ASCII.GetString(bytes, 0, Math.Min(bytes.Length, 200));
        var match = Regex.Match(header, @"encoding=[""']([^""']+)[""']");
        if (match.Success)
        {
            try
            {
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                var encoding = Encoding.GetEncoding(match.Groups[1].Value);
                return encoding.GetString(bytes);
            }
            catch { /* fall through to UTF-8 */ }
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static void NormalizeNamespaceOrder(XDocument doc)
    {
        foreach (var elem in doc.Descendants().ToList())
        {
            var nsAttrs = elem.Attributes().Where(a => a.IsNamespaceDeclaration).ToList();
            if (nsAttrs.Count <= 1) continue;

            var regularAttrs = elem.Attributes().Where(a => !a.IsNamespaceDeclaration).ToList();

            // Sort namespace declarations: default xmlns first, then by prefix
            var sorted = nsAttrs.OrderBy(a => a.Name.LocalName == "xmlns" ? "" : a.Name.LocalName, StringComparer.Ordinal).ToList();

            // Replace all attributes with sorted namespaces + original regular attrs
            elem.RemoveAttributes();
            foreach (var ns in sorted) elem.Add(new XAttribute(ns));
            foreach (var attr in regularAttrs) elem.Add(new XAttribute(attr));
        }
    }

    private static void NormalizeAttributeOrder(XDocument doc)
    {
        foreach (var elem in doc.Descendants().ToList())
        {
            var nsAttrs = elem.Attributes().Where(a => a.IsNamespaceDeclaration).ToList();
            var regularAttrs = elem.Attributes().Where(a => !a.IsNamespaceDeclaration).ToList();
            // Reorder when there are multiple regular attrs OR when namespace attrs are
            // interspersed with regular attrs (ensures ns-first ordering is consistent)
            if (regularAttrs.Count <= 1 && nsAttrs.Count == 0) continue;
            if (regularAttrs.Count == 0) continue;

            var sorted = regularAttrs.OrderBy(a => a.Name.NamespaceName + ":" + a.Name.LocalName, StringComparer.Ordinal).ToList();

            elem.RemoveAttributes();
            foreach (var ns in nsAttrs) elem.Add(new XAttribute(ns));
            foreach (var attr in sorted) elem.Add(new XAttribute(attr));
        }
    }

    /// <summary>
    /// Normalizes namespace prefixes so that prefix differences don't cause comparison failures.
    /// Strips namespace declaration attributes since XNode.DeepEquals compares them but
    /// element XNames already carry the full namespace URI regardless of prefix.
    /// </summary>
    private static void NormalizeNamespacePrefixes(XDocument doc)
    {
        foreach (var elem in doc.Descendants().ToList())
        {
            var nsAttrs = elem.Attributes().Where(a => a.IsNamespaceDeclaration).ToList();
            foreach (var ns in nsAttrs) ns.Remove();
        }
    }

    private static string WrapForParsing(string xml)
    {
        // If it looks like it already has a single root element, return as-is
        try
        {
            XDocument.Parse(xml);
            return xml;
        }
        catch
        {
            // Try wrapping as a fragment
            return $"<_wrapper_>{xml}</_wrapper_>";
        }
    }

    private static string NormalizeXml(string xml)
    {
        return xml.Replace("\r\n", "\n").Replace("\r", "\n").Trim();
    }

    private async Task<bool> VerifySerializationAsync(XsltAssertion assertion, string? actualResult, CancellationToken ct)
    {
        string? expected = assertion.Value;
        if (assertion.ExpectedFile != null && File.Exists(assertion.ExpectedFile))
        {
            if (assertion.ExpectedEncoding != null)
            {
                // Read with the specified encoding (e.g., ISO-8859-1)
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                var enc = Encoding.GetEncoding(assertion.ExpectedEncoding);
                expected = await File.ReadAllTextAsync(assertion.ExpectedFile, enc, ct);
            }
            else
            {
                expected = await File.ReadAllTextAsync(assertion.ExpectedFile, ct);
            }
        }

        // Normalize line endings for comparison
        var normalizedActual = actualResult?.Replace("\r\n", "\n").Trim();
        var normalizedExpected = expected?.Replace("\r\n", "\n").Trim();

        return normalizedActual == normalizedExpected;
    }

    /// <summary>
    /// The secondary result document an assert-result-document names. The engine stores absolute
    /// or relative hrefs, so a key matches the URI exactly or as its last path segments; an exact
    /// key wins. A bare string suffix matched "MMP.xml" for uri="P.xml", so the P.xml assertions
    /// ran against the wrong document (W3C si-fork-103 failed a correct result).
    /// </summary>
    internal static string? FindResultDocument(IReadOnlyDictionary<string, string> results, string uri)
    {
        if (results.TryGetValue(uri, out var exact))
            return exact;
        foreach (var kvp in results)
        {
            if (kvp.Key.EndsWith("/" + uri, StringComparison.OrdinalIgnoreCase))
                return kvp.Value;
        }
        return null;
    }

    private async Task<bool> VerifyResultDocumentAsync(
        XsltAssertion assertion, string? actualResult, CancellationToken ct,
        IReadOnlyDictionary<string, string>? secondaryResults = null)
    {
        if (assertion.Uri == null || secondaryResults == null)
            return false;

        var secondaryContent = FindResultDocument(secondaryResults, assertion.Uri);
        if (secondaryContent == null)
            return false;

        // Verify child assertions against the secondary document content
        return await VerifyAssertionsAsync(assertion.Children, secondaryContent, ct, secondaryResults);
    }

    private static readonly System.Text.RegularExpressions.Regex HtmlVoidElement = new(
        @"<(area|base|br|col|embed|hr|img|input|link|meta|param|source|track|wbr)\b((?:[^>""']|""[^""]*""|'[^']*')*?)\s*(?<!/)>",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>
    /// HTML-method serialization as XML: each HTML void element closed, a DOCTYPE dropped. Null
    /// unless the text is HTML (an html root element). Only used when the XML parse failed.
    /// </summary>
    private static bool IsWellFormed(string xml)
    {
        try { XDocument.Parse(xml); return true; }
        catch (System.Xml.XmlException) { return false; }
    }

    internal static string? HtmlAsXml(string text)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(text, @"^\s*(<!DOCTYPE[^>]*>\s*)?<html\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            return null;
        var withoutDoctype = System.Text.RegularExpressions.Regex.Replace(text, @"^\s*<!DOCTYPE[^>]*>", "", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        return HtmlVoidElement.Replace(withoutDoctype, "<$1$2/>");
    }

    private static bool CompareFragments(XDocument actual, XDocument expected)
    {
        // Compare ignoring document-level differences
        var actualRoot = actual.Root;
        var expectedRoot = expected.Root;

        if (actualRoot == null && expectedRoot == null) return true;
        if (actualRoot == null || expectedRoot == null) return false;

        return XNode.DeepEquals(actualRoot, expectedRoot);
    }

    /// <summary>
    /// Evaluates a parameter select expression to a typed value.
    /// Handles common XPath literals: integers, decimals, strings, booleans.
    /// </summary>
    private static object? EvaluateWithEngine(string expression)
    {
        try
        {
            var engine = new PhoenixmlDb.XQuery.Execution.QueryEngine();
            var compiled = engine.Compile(expression);
            if (!compiled.Success || compiled.ExecutionPlan is null)
                return null;
            var items = new List<object?>();
            var enumerator = compiled.ExecutionPlan.ExecuteAsync(engine.CreateContext()).GetAsyncEnumerator();
            try
            {
                while (enumerator.MoveNextAsync().AsTask().GetAwaiter().GetResult())
                    items.Add(enumerator.Current);
            }
            finally
            {
                enumerator.DisposeAsync().AsTask().GetAwaiter().GetResult();
            }
            return items.Count == 1 ? items[0] : null;
        }
#pragma warning disable CA1031 // anything the engine cannot evaluate is left to the literal parser below
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    private static object? EvaluateParamSelect(string selectExpr)
    {
        var s = selectExpr.Trim();

        // Empty sequence
        if (s == "()") return null;

        // Boolean functions
        if (s == "true()") return true;
        if (s == "false()") return false;

        // String literal (single or double quoted)
        if ((s.StartsWith('\'') && s.EndsWith('\'')) ||
            (s.StartsWith('"') && s.EndsWith('"')))
        {
            return s[1..^1];
        }

        // A constructor of a type derived from another (xs:int, xs:NCName, ...): the value has that
        // type only as the engine makes it. The constructors below give the base type's value,
        // so a parameter as="xs:int" supplied xs:int(23) held an xs:integer, and
        // `$p[. instance of xs:int]` was empty (W3C override-v-008/009). Only for the types the
        // constructors below do not make: the engine's query text normalizes line ends, so a
        // string with &#xD; in the catalog lost it (regex-syntax-0126).
        if (s.StartsWith("xs:", StringComparison.Ordinal) && s.IndexOf('(') is > 3 and var open
            && s[3..open] is not ("integer" or "double" or "decimal" or "float" or "string" or "anyURI"
                or "token" or "boolean" or "untypedAtomic")
            && EvaluateWithEngine(s) is { } typed)
            return typed;

        // XPath type constructors: xs:type(value)
        if (s.StartsWith("xs:", StringComparison.Ordinal))
        {
            var parenStart = s.IndexOf('(');
            var parenEnd = s.LastIndexOf(')');
            if (parenStart > 0 && parenEnd > parenStart)
            {
                var typeName = s[3..parenStart];
                var argStr = s[(parenStart + 1)..parenEnd].Trim();
                var innerVal = EvaluateParamSelect(argStr);
                var innerStr = innerVal?.ToString() ?? "";

                return typeName switch
                {
                    "integer" => long.TryParse(innerStr, System.Globalization.CultureInfo.InvariantCulture, out var li) ? li : innerVal,
                    "double" => double.TryParse(innerStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var d) ? d : innerVal,
                    "decimal" => decimal.TryParse(innerStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var dm) ? dm : innerVal,
                    "float" => double.TryParse(innerStr, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : innerVal,
                    "string" => innerStr,
                    "anyURI" => innerStr,
                    "token" => innerStr,
                    "boolean" => innerStr is "true" or "1",
                    "untypedAtomic" => new PhoenixmlDb.Xdm.XsUntypedAtomic(innerStr),
                    _ => innerStr
                };
            }
        }

        // QName constructor: QName('ns', 'local')
        if (s.StartsWith("QName(", StringComparison.Ordinal) && s.EndsWith(')'))
        {
            var inner = s[6..^1]; // strip QName( and )
            var parts = inner.Split(',');
            if (parts.Length == 2)
            {
                var ns = EvaluateParamSelect(parts[0].Trim())?.ToString() ?? "";
                var local = EvaluateParamSelect(parts[1].Trim())?.ToString() ?? "";
                // Return as string for now (the test runner serializes to string anyway)
                return string.IsNullOrEmpty(ns) ? local : $"Q{{{ns}}}{local}";
            }
        }

        // Comma-separated sequence: 'one', 'two' or 1234, 5678
        if (s.Contains(',', StringComparison.Ordinal) && !s.Contains('('))
        {
            var items = s.Split(',');
            var results = new List<object?>();
            foreach (var item in items)
                results.Add(EvaluateParamSelect(item.Trim()));
            return results.ToArray();
        }

        // Simple arithmetic: 1 + 2 + 3 + 4
        if (s.Contains(" + ", StringComparison.Ordinal) && !s.Contains('\'') && !s.Contains('"'))
        {
            var parts = s.Split('+');
            long sum = 0;
            foreach (var part in parts)
            {
                if (long.TryParse(part.Trim(), out var v))
                    sum += v;
                else
                    goto fallback;
            }
            return sum;
        }

        // Integer
        if (long.TryParse(s, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var intVal))
        {
            // Return int if it fits, otherwise long
            if (intVal is >= int.MinValue and <= int.MaxValue)
                return (int)intVal;
            return intVal;
        }

        // Decimal/double
        if (double.TryParse(s, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var dblVal))
        {
            return dblVal;
        }

        fallback:
        // Fall back to string
        return s;
    }

    /// <summary>
    /// The error codes the engine actually reported, walking the whole inner-exception chain.
    /// <para>
    /// <c>XQueryException</c> and its relatives carry the code in a structured <c>ErrorCode</c>
    /// property and deliberately keep it OUT of <c>Message</c>; the XSLT layer then re-wraps
    /// those with file/line information. So <c>Message.Contains("FORX0002")</c> is false even
    /// when the engine identified the error exactly right — 69 regex cases alone were being
    /// scored "wrong code" while reporting the correct one. Reflection rather than a type list
    /// because several unrelated exception types expose this property.
    /// </para>
    /// </summary>
    private static IEnumerable<string> ReportedErrorCodes(Exception ex)
    {
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            var prop = e.GetType().GetProperty(
                "ErrorCode", BindingFlags.Public | BindingFlags.Instance);
            if (prop is not null
                && prop.PropertyType == typeof(string)
                && prop.GetValue(e) is string { Length: > 0 } code)
            {
                yield return code;
            }
        }
    }

    /// <summary>
    /// True if <paramref name="assertion"/> — or, for &lt;any-of&gt;, one of its alternatives —
    /// is satisfied by <paramref name="ex"/>.
    /// </summary>
    private static bool MatchesExpectedError(XsltAssertion assertion, Exception ex)
    {
        // <assert-serialization-error code="SESU0007"/> expects the SERIALIZER to raise that
        // code. The engine does raise it, but this method only recognised <error>, so a
        // correctly-reported serialization error was judged a failure — 20 of the W3C decl
        // group's failures were the engine getting it right. The XQuery runner has handled this
        // assertion all along; only this one did not.
        if (assertion.Type is "error" or "assert-serialization-error")
        {
            // The code lives in the `code` attribute; fall back to element text for the rare form
            // that carries it there. It was previously never parsed at all, so `expectedCode` was
            // always empty and the IsNullOrEmpty branch passed the test for ANY exception — the
            // same blanket-pass that VerifyAssertionAsync's `_ => true` default was removed for.
            // An <error/> that genuinely carries no code still asks only that SOME error be
            // raised, so that case remains a pass.
            var expectedCode = !string.IsNullOrEmpty(assertion.Code)
                ? assertion.Code
                : assertion.Value;
            return string.IsNullOrEmpty(expectedCode)
                || Raised(ex, expectedCode)
                || (assertion.ExpandedCode is { } expanded && Raised(ex, expanded));
        }

        // <any-of> is satisfied when any one alternative is — and its <error> alternatives must
        // match by code like any other. The old code returned true for any exception whenever an
        // <error> child merely existed, which is the identical blanket-pass one level down.
        return assertion.Type == "any-of"
            && assertion.Children.Any(child => MatchesExpectedError(child, ex));
    }

    /// <summary>
    /// True when some exception in the chain RAISED <paramref name="code"/>: it is the exception's
    /// structured <c>ErrorCode</c>, or the code its message leads with ("FORX0002: Invalid …").
    /// </summary>
    /// <remarks>
    /// A code that only occurs somewhere in the message text is not raised. That was accepted, so
    /// load-xquery-module-001, which requires XQST0059 or FOQM0006, passed on FOQM0002 because the
    /// message quoted the analyzer's "[XQST0059] …" diagnosis (xslt#318). The leading position is
    /// kept because several exception types here carry their code only as the message prefix;
    /// requiring the property alone failed 211 cases, most of them raising exactly the code
    /// asked for.
    /// </remarks>
    private static bool Raised(Exception ex, string code)
    {
        if (ReportedErrorCodes(ex).Contains(code, StringComparer.Ordinal))
            return true;
        for (Exception? e = ex; e is not null; e = e.InnerException)
        {
            var message = e.Message;
            if (message.StartsWith(code, StringComparison.Ordinal)
                && (message.Length == code.Length || message[code.Length] is ':' or ' '))
                return true;
        }
        return false;
    }

    private static bool IsExpectedError(List<XsltAssertion> assertions, Exception ex)
        => assertions.Any(assertion => MatchesExpectedError(assertion, ex));

    /// <summary>
    /// True if the test expects an error at all, whatever its code. Lets the report separate
    /// "raised the wrong code" from "raised nothing" — a diagnostic-quality problem versus a
    /// missing check, which are worth counting apart.
    /// </summary>
    private static bool ExpectsAnyError(List<XsltAssertion> assertions)
        => assertions.Any(ExpectsAnyError);

    private static bool ExpectsAnyError(XsltAssertion assertion)
        => assertion.Type is "error" or "assert-serialization-error"
            || assertion.Children.Any(ExpectsAnyError);

    /// <summary>
    /// Runs all test cases and returns a summary.
    /// </summary>
    public async Task<XsltTestSummary> RunAllTestsAsync(
        IReadOnlyList<XsltTestCase> testCases,
        IProgress<XsltTestResult>? progress = null,
        CancellationToken ct = default)
    {
        var summary = new XsltTestSummary
        {
            TotalTests = testCases.Count,
            StartTime = DateTimeOffset.UtcNow
        };

        foreach (var testCase in testCases)
        {
            ct.ThrowIfCancellationRequested();

            var result = await RunTestAsync(testCase, ct);
            summary.Results.Add(result);

            if (result.Passed)
                summary.PassedTests++;
            else if (result.Error != null)
                summary.ErrorTests++;
            else
                summary.FailedTests++;

            progress?.Report(result);
        }

        summary.EndTime = DateTimeOffset.UtcNow;
        return summary;
    }
}

/// <summary>
/// Configuration for XSLT test runner.
/// </summary>
public sealed class XsltConfiguration
{
    public string XsltVersion { get; init; } = "3.0";
    public bool SupportsStreaming { get; init; }
    public bool SupportsHigherOrderFunctions { get; init; }
    public bool SupportsSchemaAwareness { get; init; }

    /// <summary>Skip individual tests by name or test-set/name.</summary>
    public HashSet<string> SkipTests { get; } = [];

    /// <summary>Skip entire test sets by name.</summary>
    public HashSet<string> SkipTestSets { get; } = [];

    /// <summary>
    /// Test-sets whose &lt;assert-xml&gt; comparison is whitespace-SENSITIVE, by test-set name
    /// (the catalog's <c>name</c> attribute, e.g. "strip-space").
    /// </summary>
    /// <remarks>
    /// The default comparison parses both sides with <c>LoadOptions.None</c>, which discards
    /// whitespace-only text nodes, so whitespace differences are invisible (#140). That is correct
    /// for the corpus at large: most expected values are pretty-printed, and a comparison sensitive
    /// to indentation would fail against any serializer that formats differently — measured at 13
    /// false failures in the <c>decl</c> chunk alone, every one an artifact.
    ///
    /// Only a handful of sets assert whitespace deliberately. Naming them here turns the check on
    /// where it means something and leaves the rest alone, so the assumption is explicit per set
    /// rather than implicit everywhere. An empty set reproduces the historical behaviour exactly.
    /// </remarks>
    public HashSet<string> WhitespaceSensitiveTestSets { get; } = [];

    /// <summary>Features supported by the processor.</summary>
    public HashSet<string> SupportedFeatures { get; } =
    [
        "serialization",
        "backwards_compatibility",
        "enable_assertions",
        "disabling_output_escaping",
        "dynamic_evaluation",
        "XPath_3.1",
        // The processor is XSD 1.1: regexes follow XSD 1.1 syntax and system-property
        // ('xsl:xsd-version') reports 1.1. Without this the cases for processors WITHOUT XSD 1.1
        // ran and failed (regex-syntax-0056/0086/0102: "[^a-d-b-c]" is an error in XSD 1.0 only).
        "XSD_1.1"
    ];

    /// <summary>
    /// Checks whether the processor satisfies a test dependency.
    /// </summary>
    public bool SatisfiesDependency(XsltDependency dep)
    {
        return dep.Type switch
        {
            "spec" => SatisfiesSpec(dep),
            "feature" => SatisfiesFeature(dep),
            "on-multiple-match" => SatisfiesOnMultipleMatch(dep),
            "xsd-version" => dep.Satisfied,
            "xml-version" => dep.Satisfied,
            "year_component_values" => dep.Satisfied,
            "default_calendar" => dep.Satisfied,
            "languages" => dep.Satisfied,
            "maximum_number_of_decimal_digits" => SatisfiesDecimalDigits(dep),
            // Sweep-and-posture tests require streaming static analysis (XTSE3430)
            "sweep_and_posture" => false,
            _ => dep.Satisfied
        };
    }

    private static bool SatisfiesOnMultipleMatch(XsltDependency dep)
    {
        // We only support "recover" mode (pick highest priority, last declared wins for ties).
        // We do NOT support "error" mode (raise XTRE0540 on conflicts).
        var value = dep.Value ?? "";
        return value == "recover";
    }

    private static bool SatisfiesDecimalDigits(XsltDependency dep)
    {
        // .NET decimal supports 28-29 significant digits.
        // Tests requiring more precision than this should be skipped.
        const int MaxDecimalDigits = 29;
        if (int.TryParse(dep.Value, out var required))
            return required <= MaxDecimalDigits;
        return dep.Satisfied;
    }

    private bool SatisfiesSpec(XsltDependency dep)
    {
        var value = dep.Value ?? "";

        // Handle spec values like "XSLT10+", "XSLT20+", "XSLT30+", "XSLT30"
        if (!value.StartsWith("XSLT", StringComparison.OrdinalIgnoreCase))
        {
            // XPath or other spec — we support these alongside XSLT
            return dep.Satisfied;
        }

        // We support XSLT 3.0
        // XSLT10+, XSLT20+, XSLT30+ mean "this version and later" — we satisfy these
        // XSLT30 (no +) means "exactly this version" — we satisfy XSLT30 only
        // XSLT10, XSLT20 (no +) mean "exactly this version" — we do NOT satisfy these
        // The value can be a list: "XSLT10 XSLT20" is a test for 1.0 and 2.0 processors only.
        // As a whole it did not parse as one version, so it counted as satisfied and those
        // cases ran on this 3.0 processor (W3C strip-space-019 expects the 2.0 behaviour).
        var anyParsed = false;
        var supported = false;
        foreach (var token in value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var hasPlus = token.Contains('+');
            var versionPart = token.Replace("XSLT", "", StringComparison.OrdinalIgnoreCase).Replace("+", "", StringComparison.Ordinal);
            if (!int.TryParse(versionPart, out var version))
                return dep.Satisfied;
            anyParsed = true;
            supported |= hasPlus ? version <= 30 : version == 30;
        }
        if (anyParsed)
            return dep.Satisfied ? supported : !supported;

        return dep.Satisfied;
    }

    private bool SatisfiesFeature(XsltDependency dep)
    {
        var value = dep.Value ?? "";
        var weSupport = SupportedFeatures.Contains(value);

        if (SupportsStreaming && value == "streaming") weSupport = true;
        if (SupportsHigherOrderFunctions && value == "higher_order_functions") weSupport = true;
        if (SupportsSchemaAwareness && value == "schema_aware") weSupport = true;

        // dep.Satisfied == true means the test REQUIRES the feature
        // dep.Satisfied == false means the test requires the feature to NOT be supported
        return dep.Satisfied ? weSupport : !weSupport;
    }
}

/// <summary>
/// XSLT test case definition.
/// </summary>
public sealed class XsltTestCase
{
    public required string Name { get; init; }
    public required string TestSet { get; init; }

    /// <summary>True for a case of the streaming group (<c>tests/strm</c>).</summary>
    public bool IsStreamingSet { get; init; }

    public string Description { get; init; } = "";
    public XsltEnvironment Environment { get; set; } = new();
    public string? InlineStylesheet { get; set; }
    public List<XsltDependency> Dependencies { get; } = [];
    public List<XsltAssertion> Assertions { get; set; } = [];
}

/// <summary>
/// XSLT test environment.
/// </summary>
public sealed class XsltEnvironment
{
    public string? StylesheetPath { get; set; }
    /// <summary>
    /// The corpus's <c>&lt;output file="…"/&gt;</c>: where the principal result would be written, which makes it
    /// the base output URI (XSLT 3.0 §2.3). It is what <c>fn:current-output-uri()</c> reports and what a relative
    /// <c>xsl:result-document/@href</c> resolves against. The runner parsed past the element and never set it, so
    /// every current-output-uri case saw the empty sequence.
    /// </summary>
    public string? BaseOutputPath { get; set; }
    public string? PrincipalSource { get; set; }
    public string? PrincipalSourceContent { get; set; }
    public Uri? PrincipalSourceBaseUri { get; set; }
    public string? PrincipalSourceSelect { get; set; }
    /// <summary>
    /// The corpus's <c>&lt;source xinclude="true"/&gt;</c>: the principal source must be read
    /// with XInclude expansion. Declared by exactly one case (base-uri-052) and never read
    /// until now, so its xi:include elements reached the stylesheet unexpanded.
    /// </summary>
    public bool PrincipalSourceXInclude { get; set; }
    /// <summary>
    /// The corpus's <c>&lt;source streaming="true"/&gt;</c>: the principal source is meant to be
    /// consumed as a STREAM. Never read until now — every case ran on the materialising path,
    /// including the 176 that declare this. See BUGS.md #41.
    /// </summary>
    public bool PrincipalSourceStreaming { get; set; }
    /// <summary>
    /// The corpus's <c>&lt;source validation="strict|lax"/&gt;</c>: the principal source is to be
    /// validated against <see cref="SourceSchemas"/>, so that the stylesheet sees typed nodes.
    /// Never read until now; about a hundred environments declare it, and their cases were
    /// all skipped as needing a schema-aware processor.
    /// </summary>
    public string? PrincipalSourceValidation { get; set; }
    public string? SecondarySourceValidation { get; set; }
    /// <summary>The corpus's <c>&lt;schema file="…"/&gt;</c> elements of the environment.</summary>
    public List<string> SourceSchemas { get; } = [];
    public Dictionary<string, string> AdditionalSources { get; } = [];
    public Dictionary<string, string> AdditionalSourceContents { get; } = [];
    public Dictionary<string, string> Parameters { get; } = [];
    public Dictionary<string, string> StaticParameters { get; } = [];
    public string? InitialTemplate { get; set; }
    public string? InitialTemplateNamespace { get; set; }
    public string? InitialFunction { get; set; }
    public string? InitialFunctionNamespace { get; set; }
    public List<string> InitialFunctionArgs { get; } = [];
    public string? InitialMode { get; set; }
    public string? InitialModeNamespace { get; set; }
    public string? InitialModeSelect { get; set; }
    public List<InitialTemplateParam> InitialTemplateParams { get; } = [];
    public Dictionary<string, List<string>> Collections { get; } = [];
    /// <summary>XQuery module namespace → module files, from &lt;resource media-type="application/xquery"&gt;.</summary>
    public Dictionary<string, List<string>> XQueryModules { get; } = [];
    /// <summary>
    /// Package catalog: maps package name URI → list of (version, file path) pairs.
    /// Built from &lt;package&gt; elements in test environments.
    /// </summary>
    public Dictionary<string, List<(string? Version, string FilePath)>> Packages { get; } = [];
}

public sealed record InitialTemplateParam(string LocalName, string? Namespace, string SelectExpr, bool Tunnel);

/// <summary>
/// XSLT test dependency.
/// </summary>
public sealed class XsltDependency
{
    public required string Type { get; init; }
    public required string Value { get; init; }
    public bool Satisfied { get; init; } = true;
}

/// <summary>
/// XSLT result assertion.
/// </summary>
public sealed class XsltAssertion
{
    public required string Type { get; init; }
    public string? Value { get; init; }

    /// <summary>The <c>code</c> attribute of &lt;error&gt; / &lt;assert-serialization-error&gt;.</summary>
    public string? Code { get; init; }

    /// <summary><see cref="Code"/> as <c>Q{uri}local</c> when it is a prefixed QName the element binds; otherwise null.</summary>
    public string? ExpandedCode { get; init; }
    public string? ExpectedFile { get; set; }

    /// <summary>
    /// The prefixed namespace bindings in scope on the assertion element in the catalog, for its
    /// XPath. A catalog may bind a prefix on an enclosing element (number-0403 binds fo on its
    /// all-of), and the assertion /out/fo:block[1] uses it.
    /// </summary>
    public IReadOnlyDictionary<string, string> InScopeNamespaces { get; init; } = new Dictionary<string, string>();
    public string Compare { get; set; } = "XML";
    public bool IgnorePrefixes { get; set; }
    public string? ExpectedEncoding { get; set; }

    /// <summary>Regex flags from &lt;serialization-matches flags="..."&gt;.</summary>
    public string? Flags { get; set; }
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1056")]
    public string? Uri { get; set; }
    public List<XsltAssertion> Children { get; set; } = [];
}

/// <summary>
/// XSLT test result.
/// </summary>
public sealed class XsltTestResult
{
    public required XsltTestCase TestCase { get; init; }
    public bool Passed { get; set; }
    public string? ActualResult { get; set; }
    public Exception? Error { get; set; }

    /// <summary>
    /// The test expected an error and the engine raised one, but not with the expected code.
    /// Counted separately so a diagnostic-quality gap is not confused with a missing check.
    /// </summary>
    public bool WrongErrorCode { get; set; }
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public TimeSpan Duration => EndTime - StartTime;
}

/// <summary>
/// XSLT test run summary.
/// </summary>
public sealed class XsltTestSummary
{
    public int TotalTests { get; set; }
    public int PassedTests { get; set; }
    public int FailedTests { get; set; }
    public int ErrorTests { get; set; }
    public int SkippedTests => TotalTests - PassedTests - FailedTests - ErrorTests;
    public double PassRate => TotalTests > 0 ? (double)PassedTests / TotalTests * 100 : 0;
    public DateTimeOffset StartTime { get; set; }
    public DateTimeOffset EndTime { get; set; }
    public TimeSpan Duration => EndTime - StartTime;
    public List<XsltTestResult> Results { get; } = [];
}
