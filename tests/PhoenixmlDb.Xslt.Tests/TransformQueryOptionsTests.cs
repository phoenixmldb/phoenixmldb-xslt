using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// fn:transform called from a query reads initial-match-selection, post-process and package-name
/// (F&amp;O 3.1 §16.3.2), as it does when a stylesheet calls it. The query side read none of them:
/// the selection was dropped, the post-process function was not applied, and a package-name with
/// no stylesheet option was "No stylesheet specified".
/// </summary>
public sealed class TransformQueryOptionsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phx-opt-" + Guid.NewGuid().ToString("N")[..8]);
    private const string NativeNs = "http://phoenixml.dev/ns/vendor-options";

    public TransformQueryOptionsTests()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "app.xsl"), """
            <xsl:package xmlns:xsl="http://www.w3.org/1999/XSL/Transform" version="3.0"
                         name="http://example.org/app.xsl" package-version="2.0">
              <xsl:template name="xsl:initial-template" visibility="public"><out>app</out></xsl:template>
            </xsl:package>
            """);
    }

    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private static async Task<string> Query(string xq)
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new PhoenixmlDb.Xslt.XsltTransformProvider();
        try
        {
            return await new PhoenixmlDb.XQuery.XQueryFacade().EvaluateAsync(xq);
        }
#pragma warning disable CA1031 // the test reports any error by its code and message
        catch (Exception e)
#pragma warning restore CA1031
        {
            var code = e switch
            {
                PhoenixmlDb.XQuery.Functions.XQueryException q => q.ErrorCode,
                PhoenixmlDb.XQuery.Execution.XQueryRuntimeException r => r.ErrorCode,
                _ => e.GetType().Name,
            };
            return $"ERR {code}: {e.Message}";
        }
    }

    private static string Quote(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

    private static string Stylesheet(string body) => $"""
        <xsl:stylesheet xmlns:xsl="http://www.w3.org/1999/XSL/Transform" version="3.0">
          {body}
        </xsl:stylesheet>
        """;

    [Fact]
    public async Task Initial_match_selection_is_applied()
    {
        var s = Stylesheet("""<xsl:template match="a">hit</xsl:template><xsl:template match="/">doc</xsl:template>""");
        (await Query($$"""
            string(transform(map{'stylesheet-text': {{Quote(s)}},
                'initial-match-selection': parse-xml('<a/>')/*})?output)
            """)).Should().Be("hit");
    }

    [Fact]
    public async Task Post_process_is_applied()
    {
        var s = Stylesheet("""<xsl:template match="/">r</xsl:template>""");
        (await Query($$"""
            string(transform(map{'stylesheet-text': {{Quote(s)}}, 'source-node': parse-xml('<x/>'),
                'post-process': function($uri, $value) { $uri || ':' || string($value) } })?output)
            """)).Should().Be("output:r");
    }

    [Fact]
    public async Task Package_name_finds_the_package_in_the_vendor_options_catalog()
    {
        var loc = new Uri(Path.Combine(_dir, "app.xsl")).AbsoluteUri;
        (await Query($$"""
            transform(map{'package-name': 'http://example.org/app.xsl', 'package-version': '2.0',
                'initial-template': QName('http://www.w3.org/1999/XSL/Transform', 'initial-template'),
                'delivery-format': 'serialized',
                'vendor-options': map { QName('{{NativeNs}}', 'packages') : map { 'http://example.org/app.xsl' : map { 'location' : '{{loc}}', 'version' : '2.0' } } } })?output
            """)).Should().Contain("<out>app</out>");
    }

    // A location that is not a file: URI is not read as a local path; it is FOXT0001.
    [Fact]
    public async Task A_package_location_that_is_not_a_file_is_an_error()
    {
        (await Query($$"""
            transform(map{'package-name': 'http://example.org/app.xsl', 'package-version': '2.0',
                'initial-template': QName('http://www.w3.org/1999/XSL/Transform', 'initial-template'),
                'vendor-options': map { QName('{{NativeNs}}', 'packages') : map { 'http://example.org/app.xsl' : map { 'location' : 'http://example.invalid/app.xsl', 'version' : '2.0' } } } })?output
            """)).Should().StartWith("ERR FOXT0001:");
    }

    // A relative location resolves against the query's base URI, not the process folder.
    [Fact]
    public async Task A_relative_package_location_resolves_against_the_base_uri()
    {
        var dirUri = new Uri(_dir + Path.DirectorySeparatorChar).AbsoluteUri;
        (await Query($$"""
            declare base-uri '{{dirUri}}';
            transform(map{'package-name': 'http://example.org/app.xsl', 'package-version': '2.0',
                'initial-template': QName('http://www.w3.org/1999/XSL/Transform', 'initial-template'),
                'delivery-format': 'serialized',
                'vendor-options': map { QName('{{NativeNs}}', 'packages') : map { 'http://example.org/app.xsl' : map { 'location' : 'app.xsl', 'version' : '2.0' } } } })?output
            """)).Should().Contain("<out>app</out>");
    }

    // A name the catalog does not have is FOXT0001, as on the stylesheet side.
    [Fact]
    public async Task An_unknown_package_name_is_an_error()
    {
        (await Query("""
            transform(map{'package-name': 'http://example.org/none.xsl',
                'initial-template': QName('http://www.w3.org/1999/XSL/Transform', 'initial-template')})?output
            """)).Should().StartWith("ERR FOXT0001:");
    }
}
