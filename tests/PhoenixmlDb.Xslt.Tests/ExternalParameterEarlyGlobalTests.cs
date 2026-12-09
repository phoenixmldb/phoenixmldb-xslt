using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A stylesheet parameter the caller supplies as a .NET XML node is read as a node of the run also
/// where a global variable reads it before the parameters are bound, and in its as= check. The
/// global variables are evaluated first, and they and the check read the value as supplied.
/// </summary>
public sealed class ExternalParameterEarlyGlobalTests
{
    [Fact]
    public async Task Global_variable_reads_a_dotnet_node_parameter_as_a_node()
    {
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(
            "<xsl:stylesheet version='3.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'>"
            + "<xsl:output method='text'/><xsl:param name='p' as='element()'/>"
            + "<xsl:variable name='v' select='name($p/*)'/>"
            + "<xsl:template match='/'><xsl:value-of select='$v, name($p/*), $p is $p' separator='|'/></xsl:template>"
            + "</xsl:stylesheet>");
        transformer.SetParameter("p", System.Xml.Linq.XElement.Parse("<a><b/></a>"));

        var result = (await transformer.TransformAsync("<r/>")).Trim();

        result.Should().Be("b|b|true");
    }
}
