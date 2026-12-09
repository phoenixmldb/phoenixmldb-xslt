using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A raw fn:transform result is the sequence the initial template returns, in order, also when it
/// mixes constructed markup with items from xsl:sequence. The items were returned and the markup,
/// written to the output beside them, was dropped.
/// </summary>
public sealed class RawMixedResultTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phoenixml-rawmixed-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task Raw_result_keeps_markup_and_items_in_order()
    {
        var inner = Path.Combine(_dir, "inner.xsl");
        await File.WriteAllTextAsync(inner,
            "<xsl:stylesheet version='3.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'>"
            + "<xsl:template name='t'><a/><xsl:sequence select='1'/></xsl:template></xsl:stylesheet>",
            TestContext.Current.CancellationToken);
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(
            "<xsl:stylesheet version='3.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform' xmlns:xs='http://www.w3.org/2001/XMLSchema'>"
            + "<xsl:output method='text'/><xsl:param name='inner'/>"
            + "<xsl:template match='/'><xsl:variable name='r' select=\"transform(map{'stylesheet-location': string($inner), "
            + "'initial-template': QName('', 't'), 'delivery-format': 'raw'})?output\"/>"
            + "<xsl:value-of select='count($r), $r[1] instance of element(a), $r[2] instance of xs:integer, $r[2]' separator='|'/>"
            + "</xsl:template></xsl:stylesheet>");
        transformer.SetParameter("inner", (object)new Uri(inner).AbsoluteUri);

        var result = (await transformer.TransformAsync("<r/>")).Trim();

        result.Should().Be("2|true|true|1");
    }
}
