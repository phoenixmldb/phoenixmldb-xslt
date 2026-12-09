using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// fn:transform's initial-mode, initial-template and global-context-item options, called from a
/// stylesheet (XsltTransformFunction) and from a query (XsltTransformProvider), as
/// <see cref="TransformSourceLocationTests"/> compares source-location: the two hosts must give the
/// same result. The query side read initial-mode as a string, so a mode in a namespace lost its
/// namespace; read a "Q{uri}local" initial-template as a plain name; and did not read
/// global-context-item.
/// </summary>
public sealed class TransformQNameOptionParityTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phoenixml-qnameopt-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private async Task<string> WriteAsync(string name, string text)
    {
        var path = Path.Combine(_dir, name);
        await File.WriteAllTextAsync(path, text, TestContext.Current.CancellationToken);
        return new Uri(path).AbsoluteUri;
    }

    private static async Task<string> ViaXsltAsync(string optionEntries)
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync(
            "<xsl:stylesheet version='3.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'>"
            + "<xsl:output method='text'/>"
            + $"<xsl:template match='/' name='xsl:initial-template'><xsl:value-of select=\"transform(map {{ {optionEntries} }})?output\"/></xsl:template>"
            + "</xsl:stylesheet>");
        t.SetInitialTemplate("initial-template", "http://www.w3.org/1999/XSL/Transform");
        return (await t.TransformAsync((string?)null)).Trim();
    }

    private static async Task<string> ViaXQueryAsync(string optionEntries)
        => (await new PhoenixmlDb.XQuery.XQueryFacade()
            .EvaluateAsync($"string(transform(map {{ {optionEntries} }})?output)")).Trim();

    private static async Task BothHostsGiveAsync(string optionEntries, string expected)
    {
        (await ViaXsltAsync(optionEntries)).Should().Be(expected, "the XSLT side");
        (await ViaXQueryAsync(optionEntries)).Should().Be(expected, "the query side");
    }

    [Fact]
    public async Task Both_hosts_run_an_initial_mode_in_a_namespace()
    {
        var inner = await WriteAsync("mode.xsl",
            "<xsl:stylesheet version='3.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:m='urn:mode'>"
            + "<xsl:output method='text'/><xsl:template match='/' mode='m:x'>namespaced</xsl:template>"
            + "<xsl:template match='/' mode='x'>plain</xsl:template></xsl:stylesheet>");
        var input = await WriteAsync("input.xml", "<r/>");

        await BothHostsGiveAsync(
            $"'stylesheet-location': '{inner}', 'source-location': '{input}', "
            + "'initial-mode': QName('urn:mode', 'm:x'), 'delivery-format': 'serialized'",
            "namespaced");
    }

    [Fact]
    public async Task Both_hosts_read_an_initial_template_given_as_a_braced_uri_name()
    {
        var inner = await WriteAsync("template.xsl",
            "<xsl:stylesheet version='3.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:t='urn:template'>"
            + "<xsl:output method='text'/><xsl:template name='t:main'>namespaced</xsl:template>"
            + "<xsl:template name='main'>plain</xsl:template></xsl:stylesheet>");

        await BothHostsGiveAsync(
            $"'stylesheet-location': '{inner}', 'initial-template': 'Q{{urn:template}}main', 'delivery-format': 'serialized'",
            "namespaced");
    }

    [Fact]
    public async Task Both_hosts_give_the_global_context_item()
    {
        var inner = await WriteAsync("global.xsl",
            "<xsl:stylesheet version='3.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'>"
            + "<xsl:output method='text'/><xsl:variable name='g' select='string(.)'/>"
            + "<xsl:template name='xsl:initial-template'><xsl:value-of select='$g'/></xsl:template></xsl:stylesheet>");

        await BothHostsGiveAsync(
            $"'stylesheet-location': '{inner}', 'global-context-item': 'hello', "
            + "'initial-template': QName('http://www.w3.org/1999/XSL/Transform', 'xsl:initial-template'), 'delivery-format': 'serialized'",
            "hello");
    }
}
