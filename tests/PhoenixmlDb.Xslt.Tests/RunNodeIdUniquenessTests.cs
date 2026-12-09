using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// In one run, the nodes of the source document, of two temporary trees and of an fn:transform
/// result have different ids: no two different nodes share one. generate-id is made from a node's
/// id (with the tree taken as 0 for the run's own and temporary trees), so equal ids give equal
/// generated ids.
/// </summary>
public class RunNodeIdUniquenessTests
{
    [Fact]
    public async Task The_nodes_of_one_run_have_different_ids()
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new PhoenixmlDb.Xslt.XsltTransformProvider();
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync("""
            <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="text"/>
              <xsl:template match="/">
                <xsl:variable name="t1"><a><b>1</b><c>2</c></a></xsl:variable>
                <xsl:variable name="t2"><p q="1"><r/>x</p></xsl:variable>
                <xsl:variable name="inner" select="'&lt;xsl:stylesheet version=&quot;3.0&quot; xmlns:xsl=&quot;http://www.w3.org/1999/XSL/Transform&quot;&gt;&lt;xsl:template match=&quot;/&quot;&gt;&lt;m&gt;&lt;n/&gt;&lt;o&gt;y&lt;/o&gt;&lt;/m&gt;&lt;/xsl:template&gt;&lt;/xsl:stylesheet&gt;'"/>
                <xsl:variable name="r" select="transform(map{'stylesheet-text': $inner, 'source-node': .})?output"/>
                <xsl:variable name="all" select="(//node(), //@*, $t1//node(), $t2//node(), $t2//@*, $r//node())"/>
                <xsl:value-of select="count($all), count(distinct-values($all ! generate-id(.))), count($r//node()) gt 0"/>
              </xsl:template>
            </xsl:stylesheet>
            """);
        var result = (await t.TransformAsync("<s><u v='1'>z</u><w/></s>")).Trim().Split(' ');
        result[2].Should().Be("true");
        result[1].Should().Be(result[0]);
    }
}
