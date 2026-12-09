using System.Diagnostics;
using System.Net.Http;
using PhoenixmlDb.Xslt;

// Windows consoles default to a legacy code page (1252/437), and anything outside it is
// written as a replacement character. That is visible in --trace, where a template match
// renders as "[match] Line ␦ match=..." instead of "[match] Line → match=..."
// (Martin Honnen, 2026-09-27) — but the cosmetic case is not the reason this matters.
//
// The TRANSFORMATION RESULT goes to stdout through the same writer. Redirecting inherits the
// console encoding, so `xslt sheet.xsl in.xml > out.xml` on such a console wrote a file whose
// bytes were code-page encoded while its XML declaration announced UTF-8 — a corrupted document
// for any non-ASCII content, reported by nobody because it looks like a mojibake problem at the
// far end. Writing with -o was never affected: File.WriteAllText defaults to UTF-8.
//
// UTF8Encoding(false) rather than Encoding.UTF8, which carries a BOM preamble. .NET's console
// writer suppresses it today, but a BOM in front of piped XML is not a thing to leave depending
// on framework internals.
//
// Guarded because setting it is not always possible — no attached console, an unusual host, a
// platform that refuses. Failing to set an encoding must never fail the run.
try
{
    Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
}
catch (System.IO.IOException)
{
    // No console attached. Output still goes wherever it was redirected.
}
catch (PlatformNotSupportedException)
{
    // Host does not allow changing it; leave the default.
}

var options = CliOptions.Parse(args);

if (options.ShowVersion)
{
    var version = System.Reflection.Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "0.0.0";
    Console.WriteLine($"xslt {version} (PhoenixmlDb XSLT 3.0/4.0)");

    // Report the BUNDLED engines. The xquery tool had the mirror-image of this problem: it read
    // 1.6.9 while embedding PhoenixmlDb.Xslt 1.6.6, so four releases of fixes were unreachable
    // and nothing on screen said so — Martin Honnen had to infer it from a repro that kept
    // failing against a version that supposedly contained the fix. A version identifies the
    // package, not what it carries. This tool embeds PhoenixmlDb.XQuery and can drift the same
    // way, so it prints both.
    foreach (var (label, asm) in new[]
             {
                 ("PhoenixmlDb.Xslt", typeof(PhoenixmlDb.Xslt.XsltTransformer).Assembly),
                 ("PhoenixmlDb.XQuery", typeof(PhoenixmlDb.XQuery.XQueryFacade).Assembly),
                 ("PhoenixmlDb.Core", typeof(PhoenixmlDb.Core.QName).Assembly),
             })
    {
        var v = asm.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                   .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
                   .FirstOrDefault()?.InformationalVersion
                ?? asm.GetName().Version?.ToString(3)
                ?? "unknown";
        var plus = v.IndexOf('+', StringComparison.Ordinal);
        Console.WriteLine($"  {label} {(plus >= 0 ? v[..plus] : v)}");
    }
    return 0;
}

if (options.UnknownArgument is { } unknownArgument)
{
    await Console.Error.WriteLineAsync($"Error: {unknownArgument}. Run 'xslt --help' for the options.").ConfigureAwait(true);
    return 1;
}

if (options.InvalidValidation is { } invalidValidation)
{
    await Console.Error.WriteLineAsync($"Error: --validation takes strict or lax, not '{invalidValidation}'").ConfigureAwait(true);
    return 1;
}

// --xinclude-root: the folders whose files XInclude may read, as full paths. Each must exist.
var xIncludeRoots = new List<string>();
if (options.XIncludeRootMissing)
{
    await Console.Error.WriteLineAsync("Error: --xinclude-root takes a folder").ConfigureAwait(true);
    return 1;
}
foreach (var root in options.XIncludeRoots)
{
    var fullRoot = string.IsNullOrWhiteSpace(root) ? null : Path.GetFullPath(root);
    if (fullRoot is null || !Directory.Exists(fullRoot))
    {
        await Console.Error.WriteLineAsync($"Error: --xinclude-root: folder not found: '{root}'").ConfigureAwait(true);
        return 1;
    }
    xIncludeRoots.Add(fullRoot);
}

if (options.ShowHelp || options.Stylesheet == null)
{
    PrintUsage();
    return options.ShowHelp ? 0 : 1;
}

// Every output file (-o, and each xsl:result-document) is written to a temporary file next to it
// and moved into place only when the whole run has succeeded. A failure leaves no partial file and
// no old file changed; the temporary files are deleted in the finally below.
var staged = new StagedOutputFiles();
try
{
    var totalSw = Stopwatch.StartNew();

    // Load the stylesheet — accept either a local path or an http(s):// URL. URL form
    // is fetched via HttpClient so users can run e.g.
    //     xslt https://example.com/stylesheets/transform.xsl input.xml
    // without first downloading the stylesheet manually.
    string stylesheetXml;
    Uri stylesheetUri;
    var readSw = Stopwatch.StartNew();
    if (Uri.TryCreate(options.Stylesheet, UriKind.Absolute, out var absUri)
        && (absUri.Scheme == Uri.UriSchemeHttp || absUri.Scheme == Uri.UriSchemeHttps))
    {
        try
        {
            using var httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(30),
            };
            httpClient.DefaultRequestHeaders.UserAgent.ParseAdd("PhoenixmlDb.Xslt");
            stylesheetXml = await httpClient.GetStringAsync(absUri).ConfigureAwait(true);
            stylesheetUri = absUri;
        }
        catch (HttpRequestException ex)
        {
            await Console.Error.WriteLineAsync($"Error: Failed to fetch stylesheet '{options.Stylesheet}': {ex.Message}").ConfigureAwait(true);
            return 1;
        }
        catch (TaskCanceledException)
        {
            await Console.Error.WriteLineAsync($"Error: Timeout fetching stylesheet '{options.Stylesheet}'").ConfigureAwait(true);
            return 1;
        }
    }
    else
    {
        var stylesheetPath = Path.GetFullPath(options.Stylesheet);
        if (!File.Exists(stylesheetPath))
        {
            await Console.Error.WriteLineAsync($"Error: Stylesheet not found: {options.Stylesheet}").ConfigureAwait(true);
            return 1;
        }
        stylesheetXml = await PhoenixmlDb.Xslt.XmlSourceReader.ReadAsync(stylesheetPath).ConfigureAwait(true);
        stylesheetUri = new Uri(stylesheetPath);
    }
    readSw.Stop();

    var compileSw = Stopwatch.StartNew();
    var transformer = new XsltTransformer();
    // Feed -p values into the static-param path too. Compile-time static parameters (used by
    // xsl:use-when / xsl:value-of in shadow attributes) are resolved during stylesheet
    // parsing; values supplied here override the param's default `select=` expression.
    Dictionary<string, string>? staticParams = null;
    if (options.Parameters.Count > 0)
    {
        staticParams = new Dictionary<string, string>();
        foreach (var (name, value) in options.Parameters)
            staticParams[name] = value;
    }
    // Tell the engine where the principal result is going, so fn:current-output-uri() has an
    // answer and relative xsl:result-document/@href resolves against it (XSLT 3.0 §2.3).
    // Reported by Martin Honnen 2026-09-06. Without -o the principal result goes to stdout, but
    // the secondary result documents are still written relative to --output-dir, or else the
    // working directory, so that directory is the base output URI: a result document's
    // current-output-uri() is then the file it is written to. It was absent, so inside
    // xsl:result-document href="result-1.xml" current-output-uri() reported "result-1.xml",
    // a relative URI (xslt#561).
    if (options.OutputFile != null)
        transformer.SetBaseOutputUri(new Uri(Path.GetFullPath(options.OutputFile)));
    else
        transformer.SetBaseOutputUri(DirectoryUri(options.OutputDir ?? Directory.GetCurrentDirectory()));

    await transformer.LoadStylesheetAsync(stylesheetXml, stylesheetUri, staticParams).ConfigureAwait(true);
    compileSw.Stop();

    if (options.Timing)
    {
        await Console.Error.WriteLineAsync(
            $"  read:    {readSw.Elapsed.TotalMilliseconds,8:F1} ms  ({stylesheetXml.Length:N0} chars)")
            .ConfigureAwait(true);
        await Console.Error.WriteLineAsync(
            $"  compile: {compileSw.Elapsed.TotalMilliseconds,8:F1} ms")
            .ConfigureAwait(true);
    }

    if (options.DryRun)
    {
        if (options.Timing)
        {
            totalSw.Stop();
            await Console.Error.WriteLineAsync(
                $"  total:   {totalSw.Elapsed.TotalMilliseconds,8:F1} ms")
                .ConfigureAwait(true);
        }
        await Console.Error.WriteLineAsync("Stylesheet compiled successfully.").ConfigureAwait(true);
        return 0;
    }

    // Wire up xsl:message output to stderr with source location
    transformer.MessageListenerWithLocation = (message, terminate, line, col) =>
    {
        var loc = line > 0 ? $" ({line}:{col})" : "";
        Console.Error.Write(terminate ? $"xsl:message terminate{loc}: " : $"xsl:message{loc}: ");
        Console.Error.WriteLine(message);
    };

    // Processor warnings go to stderr: xsl:mode warning-on-no-match and on-multiple-match="use-last"
    // with warning-on-multiple-match, and, with --stream, why a stylesheet with a streamable mode
    // read its input into memory (xslt#582). They were not written at all.
    transformer.WarningListener = warning => Console.Error.WriteLine("Warning: " + warning);

    // Set up trace listener
    if (options.Trace)
    {
        transformer.TraceListener = (depth, eventType, details) =>
        {
            var indent = new string(' ', depth * 2);
            Console.Error.WriteLine($"  {indent}[{eventType}] {details}");
        };
    }

    // Set parameters. The same -p value is fed to both the static-param and runtime-param
    // paths because the CLI doesn't (and shouldn't have to) know whether the user-named
    // parameter is declared `static="yes"`. Static-param values are consumed at compile time
    // by use-when / shadow-attribute evaluation; non-static values go to the global-init
    // path where they're cast through function-conversion against the `as` type.
    foreach (var (name, value) in options.Parameters)
    {
        transformer.SetParameter(name, value);
    }

    // Set initial template if specified
    if (options.InitialTemplate != null)
    {
        var (tName, tNs) = ResolveCliQName(options.InitialTemplate);
        transformer.SetInitialTemplate(tName, tNs);
    }

    // Set initial mode if specified
    if (options.InitialMode != null)
    {
        var (mName, mNs) = ResolveCliQName(options.InitialMode);
        transformer.SetInitialMode(mName, mNs);
    }

    // --global-context-item: a separate global context item (XSLT 3.0 §2.3.2), a local path or an
    // http(s):// URL. A streamed source cannot be the global context item, so this is how a
    // stylesheet whose globals read "." runs with a streamed source.
    if (options.GlobalContextItem != null)
    {
        string gciXml;
        Uri gciUri;
        try
        {
            if (Uri.TryCreate(options.GlobalContextItem, UriKind.Absolute, out var gciAbs)
                && (gciAbs.Scheme == Uri.UriSchemeHttp || gciAbs.Scheme == Uri.UriSchemeHttps))
            {
                using var gciHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
                gciHttp.DefaultRequestHeaders.UserAgent.ParseAdd("PhoenixmlDb.Xslt");
                gciXml = await gciHttp.GetStringAsync(gciAbs).ConfigureAwait(true);
                gciUri = gciAbs;
            }
            else
            {
                var gciPath = Path.GetFullPath(options.GlobalContextItem);
                if (!File.Exists(gciPath))
                {
                    await Console.Error.WriteLineAsync($"Error: Global context item file not found: {options.GlobalContextItem}").ConfigureAwait(true);
                    return 1;
                }
                gciXml = await PhoenixmlDb.Xslt.XmlSourceReader.ReadAsync(gciPath).ConfigureAwait(true);
                gciUri = new Uri(gciPath);
            }
            transformer.SetGlobalContextItem(gciXml, gciUri);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException or IOException)
        {
            await Console.Error.WriteLineAsync($"Error: Cannot read the global context item '{options.GlobalContextItem}': {ex.Message}").ConfigureAwait(true);
            return 1;
        }
    }

    // Load source document — accept either a local path or an http(s):// URL, mirroring
    // the stylesheet-loading code path. Streaming mode (-s) requires a local file because
    // we hand File.OpenRead to the streaming transformer; an HTTP source is downloaded
    // first and then transformed in non-streaming mode.
    string? inputXml = null;
    string? sourcePath = null;
    // Tracks whether the streaming engine was used for this run — set inside the
    // SourceFile branch once we know the source kind and whether the stylesheet
    // is streamable. Drives the post-transform dispatch (e.g. skipping
    // secondary-result-document writes that the streaming engine doesn't produce).
    bool ranStreaming = false;
    if (options.SourceFile != null)
    {
        var sourceSw = Stopwatch.StartNew();
        if (Uri.TryCreate(options.SourceFile, UriKind.Absolute, out var srcAbsUri)
            && (srcAbsUri.Scheme == Uri.UriSchemeHttp || srcAbsUri.Scheme == Uri.UriSchemeHttps))
        {
            try
            {
                using var srcHttp = new HttpClient
                {
                    Timeout = TimeSpan.FromSeconds(30),
                };
                srcHttp.DefaultRequestHeaders.UserAgent.ParseAdd("PhoenixmlDb.Xslt");
                inputXml = await srcHttp.GetStringAsync(srcAbsUri).ConfigureAwait(true);
            }
            catch (HttpRequestException ex)
            {
                await Console.Error.WriteLineAsync($"Error: Failed to fetch source '{options.SourceFile}': {ex.Message}").ConfigureAwait(true);
                return 1;
            }
            catch (TaskCanceledException)
            {
                await Console.Error.WriteLineAsync($"Error: Timeout fetching source '{options.SourceFile}'").ConfigureAwait(true);
                return 1;
            }
            transformer.SetSourceDocumentUri(srcAbsUri);
            sourceSw.Stop();
            if (options.Timing)
            {
                await Console.Error.WriteLineAsync(
                    $"  source:  {sourceSw.Elapsed.TotalMilliseconds,8:F1} ms  ({inputXml.Length:N0} chars over HTTP)")
                    .ConfigureAwait(true);
            }
            // HTTP source loaded into inputXml; skip the file-based streaming branch below.
        }
        else
        {
            sourcePath = Path.GetFullPath(options.SourceFile);
            if (!File.Exists(sourcePath))
            {
                await Console.Error.WriteLineAsync($"Error: Source file not found: {options.SourceFile}").ConfigureAwait(true);
                return 1;
            }

            transformer.SetSourceDocumentUri(new Uri(sourcePath));
        }

        // XInclude in the source, after its URI is set: only with --xinclude-root, and only below those folders.
        if (xIncludeRoots.Count > 0)
            transformer.EnableXInclude(resolver: new PhoenixmlDb.Core.Xml.LocalFileResourceResolver { AllowedRoots = xIncludeRoots });

        // Auto-stream when the stylesheet declares a streamable mode and the source is a
        // local file — the engine already supports streaming for these inputs, so the
        // CLI shouldn't make users remember --stream. --no-stream opts out; --stream is
        // unchanged (explicit opt-in still works for non-streamable stylesheets if the
        // user wants to try, with the existing fallback behaviour).
        bool effectiveStream = options.Stream
            || (!options.NoStream && sourcePath != null && transformer.HasStreamableMode);
        // --no-stream must also stop the engine's own switch to streaming for a streamable mode;
        // without this the in-memory call below streamed anyway (xslt#295).
        transformer.DisableStreaming = options.NoStream;
        transformer.StrictStreamability = options.StrictStreaming;
        transformer.StreamingFallback = options.StreamingFallback;
        // --stream asks for streaming: a run that reads the input into memory says why.
        transformer.StreamingFallbackWarnings = options.Stream;
        transformer.SourceValidation = options.SourceValidation;

        // Streaming requires a local file (we hand the path to File.OpenRead). When the
        // source is HTTP it has already been read into inputXml above; fall through to
        // the in-memory transform path.
        if (effectiveStream && sourcePath != null)
        {
            ranStreaming = true;
            sourceSw.Stop();
            // The source line is written after the transform: here the transform reads the file
            // itself, and only then is it known whether it streamed it. It was written first with
            // the label of the --stream flag, "(streaming)", also for a run that then read the
            // input into memory (xslt#653).

            if (options.OutputDir != null)
            {
                transformer.ResultDocumentHandler = href =>
                {
                    var path = ResolveResultDocumentPath(options.OutputDir, href);
                    var dir = Path.GetDirectoryName(path);
                    if (dir != null && !Directory.Exists(dir))
                        Directory.CreateDirectory(dir);
                    return staged.Track(new StreamWriter(File.Create(staged.Stage(path))));
                };
            }

            var streamTransformSw = Stopwatch.StartNew();
            if (options.OutputFile != null)
            {
                var outputPath = Path.GetFullPath(options.OutputFile);
                var outputDir = Path.GetDirectoryName(outputPath);
                if (outputDir != null && !Directory.Exists(outputDir))
                    Directory.CreateDirectory(outputDir);
                using var inputStream = File.OpenRead(sourcePath);
                // The file is created when the first output arrives: a transformation that fails
                // before it writes (XTDE3086, a static error found at the start) left an empty
                // file, or emptied a file of the same name.
                using var outputStream = new CreateOnWriteFileStream(staged.Stage(outputPath));
                await transformer.TransformAsync(inputStream, outputStream).ConfigureAwait(true);
                outputStream.EnsureCreated();
            }
            else
            {
                // Written as it is produced: collected into one string first, the result and the
                // whole input were held in memory, which then grew with the input (xslt#464).
                using var inputStream = File.OpenRead(sourcePath);
                using var inputReader = new StreamReader(inputStream);
                var stdoutWriter = new StreamWriter(
                    Console.OpenStandardOutput(), new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                await using (stdoutWriter.ConfigureAwait(true))
                {
                    using var stdout = new LastCharWriter(stdoutWriter);
                    await transformer.TransformAsync(inputReader, stdout).ConfigureAwait(true);
                    if (stdout.Last is { } last && last != '\n')
                        await stdout.WriteLineAsync().ConfigureAwait(true);
                }
            }
            streamTransformSw.Stop();

            if (options.Timing)
            {
                // The streaming branch is taken for any streamable stylesheet, but the engine
                // reads the input whole when the stylesheet starts at a named template or when
                // the streaming pass cannot answer the rule for the document node. The label said
                // "(streaming)" for those runs too (xslt#463).
                var how = transformer.LastTransformStreamed
                    ? "(streaming)"
                    : "(not streamed: the input was read into memory)";
                var source = transformer.LastTransformStreamed
                    ? "streamed by the transform"
                    : "read into memory by the transform";
                await Console.Error.WriteLineAsync(
                    $"  source:  {sourceSw.Elapsed.TotalMilliseconds,8:F1} ms  ({(options.Stream ? "" : "auto-stream: ")}{source})")
                    .ConfigureAwait(true);
                await Console.Error.WriteLineAsync(
                    $"  transform: {streamTransformSw.Elapsed.TotalMilliseconds,6:F1} ms  {how}")
                    .ConfigureAwait(true);
            }
        }
        else if (sourcePath != null)
        {
            inputXml = await PhoenixmlDb.Xslt.XmlSourceReader.ReadAsync(sourcePath).ConfigureAwait(true);
            sourceSw.Stop();

            if (options.Timing)
            {
                await Console.Error.WriteLineAsync(
                    $"  source:  {sourceSw.Elapsed.TotalMilliseconds,8:F1} ms  ({inputXml.Length:N0} chars)")
                    .ConfigureAwait(true);
            }
        }
        // else: HTTP source already loaded into inputXml above
    }
    // CA1508 claims `options.InitialTemplate == null` is always true here. It is not: the
    // property is read at the top of this method to call SetInitialTemplate, and no branch
    // between there and here returns on it. Verified empirically — with the condition in
    // place both repros in /repos/phoenixml/hang-repro complete in under a second; without
    // it they hang indefinitely. Suppressed rather than removed, because removing it
    // reintroduces BUGS.md #18.
#pragma warning disable CA1508
    else if (Console.IsInputRedirected && options.InitialTemplate == null)
#pragma warning restore CA1508
    {
        // Read XML from stdin — but only when a source document is actually wanted.
        //
        // `Console.IsInputRedirected` is true for ANY non-terminal stdin, including a pipe
        // inherited from a parent that never writes and never closes: a CI job, a script, an
        // agent harness. Reading it there blocks forever with no output and no error. Two
        // invocations were found alive at 0% CPU for 21 hours and 3 days 19 hours respectively
        // (BUGS.md #18); a managed stack showed both parked in ConsoleStream.Read.
        //
        // When -it names a template the transform starts from that template and needs no
        // source, so there is nothing to wait for. Piping input to an -it invocation is not
        // meaningful, which is why this is a guard rather than a race.
        using var reader = new StreamReader(Console.OpenStandardInput());
        inputXml = await reader.ReadToEndAsync().ConfigureAwait(true);
        if (string.IsNullOrWhiteSpace(inputXml))
            inputXml = null;
    }

    // Run the transformation (non-streaming path) — unless the streaming dispatch
    // above already produced output.
    if (!ranStreaming)
    {
        var transformSw = Stopwatch.StartNew();
        var result = await transformer.TransformAsync(inputXml).ConfigureAwait(true);
        transformSw.Stop();

        if (options.Timing)
        {
            await Console.Error.WriteLineAsync(
                $"  transform: {transformSw.Elapsed.TotalMilliseconds,6:F1} ms  ({result.Length:N0} chars output)")
                .ConfigureAwait(true);
        }

        // Write primary output
        if (options.OutputFile != null)
        {
            var outputPath = Path.GetFullPath(options.OutputFile);
            var outputDir = Path.GetDirectoryName(outputPath);
            if (outputDir != null && !Directory.Exists(outputDir))
                Directory.CreateDirectory(outputDir);
            await File.WriteAllTextAsync(staged.Stage(outputPath), result).ConfigureAwait(true);
        }
        else
        {
            Console.Write(result);
            if (result.Length > 0 && result[^1] != '\n')
                Console.WriteLine();
        }
    }

    // Write secondary result documents (non-streaming path only)
    if (!ranStreaming && transformer.SecondaryResultDocuments.Count > 0)
    {
        var baseDir = options.OutputDir ?? (options.OutputFile != null
            ? Path.GetDirectoryName(Path.GetFullPath(options.OutputFile))
            : Directory.GetCurrentDirectory());

        foreach (var (href, content) in transformer.SecondaryResultDocuments)
        {
            var secondaryPath = ResolveResultDocumentPath(baseDir!, href);
            var secondaryDir = Path.GetDirectoryName(secondaryPath);
            if (secondaryDir != null && !Directory.Exists(secondaryDir))
                Directory.CreateDirectory(secondaryDir);
            await File.WriteAllTextAsync(staged.Stage(secondaryPath), content).ConfigureAwait(true);

            if (options.Verbose)
                await Console.Error.WriteLineAsync($"  wrote: {secondaryPath}").ConfigureAwait(true);
        }

        if (options.Timing)
        {
            await Console.Error.WriteLineAsync(
                $"  secondary: {transformer.SecondaryResultDocuments.Count} document(s)")
                .ConfigureAwait(true);
        }
    }

    if (options.Timing)
    {
        totalSw.Stop();
        await Console.Error.WriteLineAsync(
            $"  total:   {totalSw.Elapsed.TotalMilliseconds,8:F1} ms")
            .ConfigureAwait(true);
        // Memory footprint — Martin Honnen specifically wants this for comparing
        // streamed vs non-streamed transforms. Mirrors xquery4's --timing memory line.
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        proc.Refresh();
        var peakBytes = proc.PeakWorkingSet64;
        var allocBytes = GC.GetTotalAllocatedBytes(precise: false);
        await Console.Error.WriteLineAsync(
            $"  memory:  peak={FormatBytes(peakBytes)}  allocated={FormatBytes(allocBytes)}")
            .ConfigureAwait(true);
    }

    staged.Commit();
    return 0;
}
catch (PhoenixmlDb.Xslt.Engine.XsltException ex)
{
    // Compose: "XSLT error at <module>:<line>:<col>: <message>". The module is most useful
    // when stylesheets are composed of imported/included files — without it, a line number
    // alone is ambiguous. Strip a "file://" prefix to keep the path readable on the console.
    var locationInfo = "";
    if (ex.Location != null)
    {
        var loc = ex.Location;
        var module = loc.Module;
        if (!string.IsNullOrEmpty(module) && module.StartsWith("file://", StringComparison.Ordinal))
        {
            try
            {
                module = new Uri(module).LocalPath;
            }
            catch (UriFormatException)
            {
                // Leave the raw URI in place — better than stripping incorrectly.
            }
        }
        var modulePart = string.IsNullOrEmpty(module) ? "" : $"{module}:";
        var linePart = loc.Line > 0 ? $"{loc.Line}:{loc.Column}" : "";
        if (modulePart.Length > 0 || linePart.Length > 0)
            locationInfo = $" at {modulePart}{linePart}".TrimEnd(':');
    }
    await Console.Error.WriteLineAsync($"XSLT error{locationInfo}: {ex.Message}").ConfigureAwait(true);
    return 2;
}
catch (PhoenixmlDb.XQuery.Parser.XQueryParseException ex)
{
    await Console.Error.WriteLineAsync($"XPath parse error: {ex.Message}").ConfigureAwait(true);
    return 2;
}
catch (PhoenixmlDb.XQuery.Execution.XQueryRuntimeException ex)
{
    // Runtime XPath/XQuery errors that escape XSLT-instruction handlers come through here —
    // surface them as clean "XQuery error: <code>: <message>" so users don't see a raw
    // .NET stack trace for a spec-defined error like XPDY0050 / XPTY0019.
    await Console.Error.WriteLineAsync($"XQuery error: {ex.ErrorCode}: {ex.Message}").ConfigureAwait(true);
    if (options.Verbose && ex.StackTrace != null)
        await Console.Error.WriteLineAsync(ex.StackTrace).ConfigureAwait(true);
    return 2;
}
catch (PhoenixmlDb.XQuery.Functions.XQueryException ex)
{
    await Console.Error.WriteLineAsync($"XQuery error: {ex.ErrorCode}: {ex.Message}").ConfigureAwait(true);
    if (options.Verbose && ex.StackTrace != null)
        await Console.Error.WriteLineAsync(ex.StackTrace).ConfigureAwait(true);
    return 2;
}
// CA1031: a command-line tool's top-level handler is exactly where catching everything is
// correct. The alternative the rule suggests — rethrow — is what produced "Unhandled
// exception" plus a stack dump on top of an already-reported error. Reporting and returning a
// non-zero exit code IS the handling.
#pragma warning disable CA1031
catch (Exception ex)
#pragma warning restore CA1031
{
    // Report and EXIT — do not rethrow. Every other handler here returns 2; this one printed
    // a clean "Error: …" line and then rethrew, so .NET added "Unhandled exception" plus a
    // full stack trace on top of it. Martin Honnen's XTDE0555 report is a transcript of
    // exactly that: the tool said the right thing and then crash-dumped over it.
    //
    // The XQueryRuntimeException handler above states the intent — "so users don't see a raw
    // .NET stack trace for a spec-defined error" — and the catch-all was undoing it for every
    // error that did not happen to be one of the three typed cases.
    await Console.Error.WriteLineAsync($"Error: {ex.Message}").ConfigureAwait(true);
    if (options.Verbose)
        await Console.Error.WriteLineAsync(ex.StackTrace).ConfigureAwait(true);
    else
        await Console.Error.WriteLineAsync("(run with --verbose for the stack trace)").ConfigureAwait(true);
    return 2;
}
finally
{
    // Deletes the temporary files of a run that did not reach Commit.
    staged.Dispose();
}

// Turns an xsl:result-document href into a filesystem path.
//
// A stylesheet that resolves its own href — resolve-uri(..., static-base-uri()), or any
// absolute URI — hands us "file:///C:/dir/out/x.xml". Path.Combine does not treat that as
// rooted, so it CONCATENATED it onto the base directory and produced
// "C:\dir\file:\C:\dir\out", which Windows rejects as a directory name. Reported by
// Martin Honnen running the xdm-persistence example: the file was written and the run then
// failed creating a directory that should never have been named.
// A directory as a file: URI that ends in "/", so that a relative reference resolves inside it.
static Uri DirectoryUri(string directory)
{
    var full = Path.GetFullPath(directory);
    if (!Path.EndsInDirectorySeparator(full))
        full += Path.DirectorySeparatorChar;
    return new Uri(full);
}

static string ResolveResultDocumentPath(string baseDir, string href)
{
    if (Uri.TryCreate(href, UriKind.Absolute, out var uri) && uri.IsFile)
        return uri.LocalPath;
    if (Path.IsPathRooted(href))
        return href;
    return Path.Combine(baseDir, href);
}

static string FormatBytes(long bytes)
{
    const double KiB = 1024d;
    const double MiB = KiB * 1024d;
    const double GiB = MiB * 1024d;
    if (bytes >= GiB) return $"{bytes / GiB:F2} GiB";
    if (bytes >= MiB) return $"{bytes / MiB:F2} MiB";
    if (bytes >= KiB) return $"{bytes / KiB:F2} KiB";
    return $"{bytes} B";
}

static (string Name, string? Namespace) ResolveCliQName(string qname)
{
    // Handle well-known prefixes
    const string xslNs = "http://www.w3.org/1999/XSL/Transform";

    if (qname.StartsWith("xsl:", StringComparison.Ordinal))
        return (qname[4..], xslNs);

    // Handle Clark notation {uri}local
    if (qname.StartsWith('{'))
    {
        var closing = qname.IndexOf('}', StringComparison.Ordinal);
        if (closing > 0)
            return (qname[(closing + 1)..], qname[1..closing]);
    }

    return (qname, null);
}

static void PrintUsage()
{
    Console.Error.WriteLine("""
        Usage: xslt [options] <stylesheet> [source]
               command | xslt [options] <stylesheet>

        Transform XML documents using XSLT 3.0/4.0 stylesheets.

        Arguments:
          <stylesheet>       Path to the XSLT stylesheet (.xsl/.xslt)
          [source]           Path to the source XML document (optional)

        Options:
          -o, --output <path>
                             Write primary output to file instead of stdout
          --output-dir <dir> Base directory for secondary result documents
          -p, --param <name>=<value>
                             Set a stylesheet parameter (repeatable)
          -it, --initial-template <name>
                             Start with a named template instead of matching
          -im, --initial-mode <name>
                             Set the initial mode for template matching
          --timing           Show parse/compile/transform timing breakdown
          --trace            Log template matching, function calls, built-in rules
          --dry-run          Parse and compile only, do not execute
          --stream           Force streaming for the source. Auto-selected for file
                             inputs when the stylesheet declares a streamable mode;
                             use this flag to force streaming on other stylesheets
                             (with the existing fallback if the body isn't streamable).
                             A run with a streamable mode that reads the input into
                             memory writes a warning that says why.
          --no-stream        Disable auto-streaming. Forces the in-memory tree path
                             even when the stylesheet declares a streamable mode.
          --strict-streaming Report XTSE3430 for a template in a streamable mode, or
                             an xsl:source-document streamable="yes" body, that is
                             not guaranteed streamable by the rules of XSLT 3.0
                             section 19.8, also where the answer depends on a
                             construct the analysis does not model (by default
                             only certain answers are reported, and the others
                             run on a buffered copy). A few constructs beyond
                             those rules that this engine streams correctly are
                             accepted. A construct that those rules find
                             guaranteed streamable but that this engine cannot
                             evaluate while streaming is phx:XTSE9430 (phx:XTDE9430
                             for xsl:source-document), not a read into memory.
                             No effect with --no-stream or --streaming-fallback.
          --streaming-fallback
                             Run a template in a streamable mode, or an
                             xsl:source-document streamable="yes" body, that is
                             not guaranteed streamable with a buffer of the input
                             it reads, instead of reporting XTSE3430. Memory then
                             grows with what is buffered.
          --global-context-item <path>
                             Use the document at this path or http(s) URL as the
                             global context item: the context item of global
                             variables and parameters. A streamed source cannot
                             be the global context item (XSLT 3.0 section 2.3.2),
                             so use this when a stylesheet with a streamable
                             initial mode has globals that read the context item.
          --validation <strict|lax>
                             Validate the source document against the schemas the
                             stylesheet imports, so its nodes are typed. An invalid
                             source is an error (XTTE1510 with strict, XTTE1515
                             with lax). Also
                             --val:strict and --val:lax. Default: the source is
                             untyped.
          --xinclude-root <dir>
                             Turn on XInclude; read local included files only
                             below <dir>. Repeatable.
          -v, --verbose      Show detailed error information
          -h, --help         Show this help message
          --version          Show version information

        Invocation styles:
          xslt style.xsl input.xml              Match templates against source
          xslt -it main style.xsl               Call named template (no source needed)
          xslt -p year=2026 style.xsl data.xml  Pass parameters
          cat data.xml | xslt style.xsl         Read source from stdin

        Secondary output:
          xsl:result-document output is written relative to --output-dir
          (defaults to the directory of --output, or current directory).

        Examples:
          xslt identity.xsl input.xml
          xslt -o result.html report.xsl data.xml
          xslt -it main -p title="Hello" generate.xsl
          xslt --output-dir ./pages book-to-html.xsl book.xml
          xslt --timing style.xsl large-input.xml
          xslt --dry-run style.xsl
          curl http://example.com/data.xml | xslt transform.xsl
        """);
}

/// <summary>
/// Parsed command-line options.
/// </summary>
file sealed class CliOptions
{
    public string? Stylesheet { get; init; }
    public string? SourceFile { get; init; }
    public string? OutputFile { get; init; }
    public string? OutputDir { get; init; }
    public string? InitialTemplate { get; init; }
    public string? InitialMode { get; init; }
    public List<(string Name, string Value)> Parameters { get; init; } = [];
    public bool Timing { get; init; }
    public bool Trace { get; init; }
    public bool DryRun { get; init; }
    public bool Stream { get; init; }
    /// <summary>True if the user passed <c>--no-stream</c> to opt out of
    /// auto-streaming on a streamable stylesheet.</summary>
    public bool NoStream { get; init; }
    /// <summary>True if the user passed <c>--strict-streaming</c>.</summary>
    public bool StrictStreaming { get; init; }
    /// <summary><c>--global-context-item</c>: a path or URI of an XML document whose document node is the global context item.</summary>
    public string? GlobalContextItem { get; init; }
    /// <summary>True if the user passed <c>--streaming-fallback</c>.</summary>
    public bool StreamingFallback { get; init; }
    /// <summary>
    /// <c>--validation strict|lax</c> (or <c>--val:strict</c>, <c>--val:lax</c>): validation of
    /// the source document. Null, the default, leaves the source untyped.
    /// </summary>
    public PhoenixmlDb.Xslt.Ast.ValidationMode? SourceValidation { get; init; }
    /// <summary>The value given to <c>--validation</c> when it is neither strict nor lax.</summary>
    public string? InvalidValidation { get; init; }
    /// <summary><c>--xinclude-root</c>, repeatable: the folders whose files XInclude may read. Empty: XInclude is off.</summary>
    public List<string> XIncludeRoots { get; init; } = [];
    /// <summary>True if <c>--xinclude-root</c> was the last argument, with no folder.</summary>
    public bool XIncludeRootMissing { get; init; }
    public string? UnknownArgument { get; init; }
    public bool ShowHelp { get; init; }
    public bool ShowVersion { get; init; }
    public bool Verbose { get; init; }

    private static PhoenixmlDb.Xslt.Ast.ValidationMode? ValidationMode(string value) => value switch
    {
        "strict" => PhoenixmlDb.Xslt.Ast.ValidationMode.Strict,
        "lax" => PhoenixmlDb.Xslt.Ast.ValidationMode.Lax,
        _ => null,
    };

    public static CliOptions Parse(string[] args)
    {
        string? stylesheet = null;
        string? sourceFile = null;
        string? outputFile = null;
        string? outputDir = null;
        string? initialTemplate = null;
        string? initialMode = null;
        var parameters = new List<(string Name, string Value)>();
        var timing = false;
        var trace = false;
        var dryRun = false;
        var stream = false;
        var noStream = false;
        var strictStreaming = false;
        var streamingFallback = false;
        var showHelp = false;
        var showVersion = false;
        var verbose = false;

        var expectingOutput = false;
        var expectingOutputDir = false;
        var expectingParam = false;
        var expectingTemplate = false;
        var expectingMode = false;
        var expectingValidation = false;
        var expectingGlobalContextItem = false;
        var expectingXIncludeRoot = false;
        var xIncludeRoots = new List<string>();
        string? globalContextItem = null;
        PhoenixmlDb.Xslt.Ast.ValidationMode? sourceValidation = null;
        string? invalidValidation = null;
        string? unknownArgument = null;

        foreach (var arg in args)
        {
            if (expectingOutput) { outputFile = arg; expectingOutput = false; continue; }
            if (expectingOutputDir) { outputDir = arg; expectingOutputDir = false; continue; }
            if (expectingTemplate) { initialTemplate = arg; expectingTemplate = false; continue; }
            if (expectingMode) { initialMode = arg; expectingMode = false; continue; }
            if (expectingGlobalContextItem) { globalContextItem = arg; expectingGlobalContextItem = false; continue; }
            if (expectingXIncludeRoot) { xIncludeRoots.Add(arg); expectingXIncludeRoot = false; continue; }
            if (expectingValidation)
            {
                sourceValidation = ValidationMode(arg);
                if (sourceValidation is null)
                    invalidValidation = arg;
                expectingValidation = false;
                continue;
            }
            if (expectingParam)
            {
                var eqIdx = arg.IndexOf('=', StringComparison.Ordinal);
                if (eqIdx > 0)
                    parameters.Add((arg[..eqIdx], arg[(eqIdx + 1)..]));
                else
                    parameters.Add((arg, ""));
                expectingParam = false;
                continue;
            }

            switch (arg)
            {
                case "-h" or "--help":
                    showHelp = true;
                    break;
                case "--version":
                    showVersion = true;
                    break;
                case "-o" or "--output":
                    expectingOutput = true;
                    break;
                case "--output-dir":
                    expectingOutputDir = true;
                    break;
                case "-p" or "--param":
                    expectingParam = true;
                    break;
                case "-it" or "--initial-template":
                    expectingTemplate = true;
                    break;
                case "-im" or "--initial-mode":
                    expectingMode = true;
                    break;
                case "--timing":
                    timing = true;
                    break;
                case "--trace":
                    trace = true;
                    break;
                case "--dry-run":
                    dryRun = true;
                    break;
                case "--stream":
                    stream = true;
                    break;
                case "--no-stream":
                    noStream = true;
                    break;
                case "--global-context-item":
                    expectingGlobalContextItem = true;
                    break;
                case "--strict-streaming":
                    strictStreaming = true;
                    break;
                case "--streaming-fallback":
                    streamingFallback = true;
                    break;
                case "-v" or "--verbose":
                    verbose = true;
                    break;
                case "--validation":
                    expectingValidation = true;
                    break;
                case "--xinclude-root":
                    expectingXIncludeRoot = true;
                    break;
                // Saxon's style: -val:strict, -val:lax.
                case "--val:strict" or "--val:lax" or "-val:strict" or "-val:lax":
                    sourceValidation = ValidationMode(arg[(arg.IndexOf(':', StringComparison.Ordinal) + 1)..]);
                    break;
                default:
                    // Handle -p name=value (combined form)
                    if (arg.StartsWith("-p:", StringComparison.Ordinal) || arg.StartsWith("--param:", StringComparison.Ordinal))
                    {
                        var paramPart = arg.StartsWith("-p:", StringComparison.Ordinal) ? arg[3..] : arg[8..];
                        var eqIdx = paramPart.IndexOf('=', StringComparison.Ordinal);
                        if (eqIdx > 0)
                            parameters.Add((paramPart[..eqIdx], paramPart[(eqIdx + 1)..]));
                        break;
                    }

                    // An option this tool does not know, or a third argument, is an error. Both were
                    // ignored: `xslt style.xsl in.xml -d out` ran without -d (there is no -d; the
                    // option is --output-dir), and the secondary results went to the current
                    // directory with no message.
                    if (arg.Length > 1 && arg[0] == '-')
                    {
                        unknownArgument ??= $"unknown option '{arg}'";
                        break;
                    }

                    // Positional arguments: stylesheet first, then source
                    if (stylesheet == null)
                        stylesheet = arg;
                    else if (sourceFile == null)
                        sourceFile = arg;
                    else
                        unknownArgument ??= $"unexpected argument '{arg}' (the stylesheet and the source are already given)";
                    break;
            }
        }

        return new CliOptions
        {
            Stylesheet = stylesheet,
            SourceFile = sourceFile,
            OutputFile = outputFile,
            OutputDir = outputDir,
            InitialTemplate = initialTemplate,
            InitialMode = initialMode,
            Parameters = parameters,
            Timing = timing,
            Trace = trace,
            DryRun = dryRun,
            Stream = stream,
            NoStream = noStream,
            StrictStreaming = strictStreaming,
            StreamingFallback = streamingFallback,
            GlobalContextItem = globalContextItem,
            SourceValidation = sourceValidation,
            InvalidValidation = expectingValidation ? "" : invalidValidation,
            XIncludeRoots = xIncludeRoots,
            XIncludeRootMissing = expectingXIncludeRoot,
            UnknownArgument = unknownArgument,
            ShowHelp = showHelp,
            ShowVersion = showVersion,
            Verbose = verbose
        };
    }
}

/// <summary>
/// Passes text through to <paramref name="inner"/>, which it does not own, and remembers the last
/// character written, so that output written as it is produced can end with a newline as output
/// written at once does.
/// </summary>
file sealed class LastCharWriter(TextWriter inner) : TextWriter
{
    public char? Last { get; private set; }

    public override System.Text.Encoding Encoding => inner.Encoding;

    public override void Write(char value)
    {
        inner.Write(value);
        Last = value;
    }

    public override void Write(char[] buffer, int index, int count)
    {
        inner.Write(buffer, index, count);
        if (count > 0) Last = buffer[index + count - 1];
    }

    public override void Write(string? value)
    {
        inner.Write(value);
        if (!string.IsNullOrEmpty(value)) Last = value[^1];
    }

    // TextWriter's own async methods run the synchronous ones on a pool thread, one task per call.
    public override Task WriteAsync(char value)
    {
        Last = value;
        return inner.WriteAsync(value);
    }

    public override Task WriteAsync(string? value)
    {
        if (!string.IsNullOrEmpty(value)) Last = value[^1];
        return inner.WriteAsync(value);
    }

    public override Task WriteAsync(char[] buffer, int index, int count)
    {
        if (count > 0) Last = buffer[index + count - 1];
        return inner.WriteAsync(buffer, index, count);
    }

    public override Task WriteAsync(ReadOnlyMemory<char> buffer, CancellationToken cancellationToken = default)
    {
        if (!buffer.IsEmpty) Last = buffer.Span[^1];
        return inner.WriteAsync(buffer, cancellationToken);
    }

    public override Task WriteLineAsync()
    {
        Last = '\n';
        return inner.WriteLineAsync();
    }

    public override void Flush() => inner.Flush();

    public override Task FlushAsync() => inner.FlushAsync();
}

/// <summary>
/// A write-only file stream that creates its file at the first write, or when
/// <see cref="EnsureCreated"/> is called after a transformation that wrote nothing.
/// </summary>
file sealed class CreateOnWriteFileStream(string path) : Stream
{
    private FileStream? _file;

    private FileStream File => _file ??= System.IO.File.Create(path);

    /// <summary>Creates the file if no output arrived, so a successful empty result gives an empty file.</summary>
    public void EnsureCreated() => _ = File;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _file?.Length ?? 0;
    public override long Position { get => _file?.Position ?? 0; set => throw new NotSupportedException(); }

    public override void Write(byte[] buffer, int offset, int count)
    {
        if (count > 0) File.Write(buffer, offset, count);
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        if (!buffer.IsEmpty) File.Write(buffer);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        => count > 0 ? File.WriteAsync(buffer, offset, count, cancellationToken) : Task.CompletedTask;

    public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        => buffer.IsEmpty ? ValueTask.CompletedTask : File.WriteAsync(buffer, cancellationToken);

    public override void Flush() => _file?.Flush();

    public override Task FlushAsync(CancellationToken cancellationToken)
        => _file?.FlushAsync(cancellationToken) ?? Task.CompletedTask;

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _file?.Dispose();
        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        if (_file is not null) await _file.DisposeAsync().ConfigureAwait(false);
        await base.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Output files written to temporary files in their own directories and moved into place together
/// by <see cref="Commit"/>, once the whole run has succeeded. <see cref="Dispose"/> deletes the
/// temporary files that were not committed: after a failed run, no partial file is left and an
/// existing file of the same name is unchanged.
/// </summary>
file sealed class StagedOutputFiles : IDisposable
{
    private readonly Dictionary<string, string> _tempByFinal = new(StringComparer.Ordinal);

    /// <summary>The temporary path to write for <paramref name="finalPath"/>.</summary>
    public string Stage(string finalPath)
    {
        var full = Path.GetFullPath(finalPath);
        var dir = Path.GetDirectoryName(full)!;
        if (_tempByFinal.Remove(full, out var previous))
            TryDelete(previous);
        var temp = Path.Combine(dir, $".{Path.GetFileName(full)}.{Guid.NewGuid():N}.tmp");
        _tempByFinal[full] = temp;
        return temp;
    }

    private readonly List<IDisposable> _writers = [];

    /// <summary>
    /// Keeps a writer the library was handed for a staged file, so it is closed before the file
    /// is moved: the library writes and flushes a result-document writer but does not dispose it.
    /// </summary>
    public TextWriter Track(TextWriter writer)
    {
        _writers.Add(writer);
        return writer;
    }

    private void CloseWriters(bool afterFailure = false)
    {
        foreach (var writer in _writers)
        {
            try
            {
                writer.Dispose();
            }
            catch (IOException) when (afterFailure)
            {
                // The run has already failed; its staged files are deleted next.
            }
        }
        _writers.Clear();
    }

    /// <summary>Moves every staged file into place, replacing an existing file.</summary>
    public void Commit()
    {
        CloseWriters();
        foreach (var (final, temp) in _tempByFinal.ToList())
        {
            if (File.Exists(temp))
                File.Move(temp, final, overwrite: true);
            _tempByFinal.Remove(final);
        }
    }

    public void Dispose()
    {
        CloseWriters(afterFailure: true);
        foreach (var temp in _tempByFinal.Values)
            TryDelete(temp);
        _tempByFinal.Clear();
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
            // Best effort: a temporary file that cannot be deleted is left behind, never moved into place.
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
