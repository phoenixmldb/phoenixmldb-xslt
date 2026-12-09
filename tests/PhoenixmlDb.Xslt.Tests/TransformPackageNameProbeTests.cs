using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// fn:transform from a query with package-name and package-version, where the catalog entry gives
/// only the location: the version is the one the package declares (xsl:package/@package-version).
/// </summary>
public sealed class TransformPackageNameProbeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phx-pkp-" + Guid.NewGuid().ToString("N")[..8]);
    private const string NativeNs = "http://phoenixml.dev/ns/vendor-options";

    public TransformPackageNameProbeTests()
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

    [Fact(Skip = "A package entry with only a location is not yet found by its declared version; tracked for a later release.")]
    public async Task A_location_only_entry_is_found_by_the_version_the_package_declares()
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new PhoenixmlDb.Xslt.XsltTransformProvider();
        var loc = new Uri(Path.Combine(_dir, "app.xsl")).AbsoluteUri;
        string result;
        try
        {
            result = await new PhoenixmlDb.XQuery.XQueryFacade().EvaluateAsync($$"""
                transform(map{'package-name': 'http://example.org/app.xsl', 'package-version': '2.0',
                    'initial-template': QName('http://www.w3.org/1999/XSL/Transform', 'initial-template'),
                    'delivery-format': 'serialized',
                    'vendor-options': map { QName('{{NativeNs}}', 'packages') : map { 'http://example.org/app.xsl' : '{{loc}}' } } })?output
                """);
        }
#pragma warning disable CA1031 // the probe reports any error by its code and message
        catch (Exception e)
#pragma warning restore CA1031
        {
            var code = e switch
            {
                PhoenixmlDb.XQuery.Functions.XQueryException q => q.ErrorCode,
                PhoenixmlDb.XQuery.Execution.XQueryRuntimeException r => r.ErrorCode,
                _ => e.GetType().Name,
            };
            result = $"ERR {code}: {e.Message}";
        }
        result.Should().Contain("<out>app</out>");
    }
}
