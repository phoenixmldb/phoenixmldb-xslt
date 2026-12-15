using System.Collections;
using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A raw fn:transform result, with a secondary result, read back while the garbage collector runs.
/// The caller builds an option value in a temporary tree of its own, which the collector can free.
/// Every node of the result must still be there. The store holds the temporary trees of a run weakly
/// (xslt#516); a returned node of the inner run must be judged by the object, not looked up in the
/// caller's store by an id that can fall in the run of a freed tree there.
/// </summary>
public class TransformResultCollectorTests
{
    private const string Xsl = "http://www.w3.org/1999/XSL/Transform";

    private const string Inner = $$"""
        <xsl:stylesheet xmlns:xsl="{{Xsl}}" version="3.0" exclude-result-prefixes="#all">
          <xsl:template name="xsl:initial-template" as="element(a)">
            <xsl:result-document href="http://www.example.com/out.xml"><out>479</out></xsl:result-document>
            <a>892</a>
          </xsl:template>
        </xsl:stylesheet>
        """;

    private const string Outer = $$"""
        <xsl:stylesheet xmlns:xsl="{{Xsl}}" xmlns:xs="http://www.w3.org/2001/XMLSchema" version="3.0" exclude-result-prefixes="#all">
          <xsl:param name="inner" as="xs:string"/>
          <xsl:template name="xsl:initial-template">
            <xsl:variable name="options" as="map(*)">
              <xsl:map>
                <xsl:map-entry key="'delivery-format'">raw</xsl:map-entry>
                <xsl:map-entry key="'stylesheet-text'" select="$inner"/>
                <xsl:map-entry key="'initial-template'" select="QName('{{Xsl}}', 'initial-template')"/>
              </xsl:map>
            </xsl:variable>
            <xsl:variable name="result" select="transform($options)"/>
            <result>
              <primary><xsl:sequence select="$result?output"/></primary>
              <secondary><xsl:sequence select="$result('http://www.example.com/out.xml')"/></secondary>
            </result>
          </xsl:template>
        </xsl:stylesheet>
        """;

    private const int Runs = 8;

    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    // The text of every node of the result, each node read through its store by id.
    private static string TextOf(object? item)
    {
        switch (item)
        {
            case XdmText text:
                return text.Value;
            case XdmNode node when node.Store is { } store:
            {
                IEnumerable<PhoenixmlDb.Core.NodeId> children = node switch
                {
                    XdmDocument d => d.Children,
                    XdmElement e => e.Children,
                    _ => [],
                };
                return string.Concat(children.Select(id => TextOf(store.GetNode(id))));
            }
            case IEnumerable items and not string:
                return string.Concat(items.Cast<object?>().Select(TextOf));
            default:
                return "";
        }
    }

    [Fact(Timeout = 60000)]
    public async Task A_raw_result_with_a_secondary_result_is_whole_while_the_collector_runs()
    {
        var results = new List<string>();
        for (var run = 0; run < Runs; run++)
        {
            // The collector stops when the run ends, when the test is cancelled, or after 20 s.
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            stop.CancelAfter(TimeSpan.FromSeconds(20));
            var collector = Task.Run(() =>
            {
                // Full collections with a pause between them: back-to-back collections leave the
                // other threads no time to run.
                while (!stop.IsCancellationRequested)
                {
                    GC.Collect();
                    Thread.Sleep(1);
                }
            }, CancellationToken.None);
            string text;
            try
            {
                var transformer = new XsltTransformer();
                await transformer.LoadStylesheetAsync(Outer);
                transformer.SetParameter("inner", (object)Inner);
                var sequence = await transformer.TransformToSequenceAsync(null, TestContext.Current.CancellationToken);
                Collect();
                text = TextOf(sequence);
            }
            finally
            {
                await stop.CancelAsync();
                await collector;
            }
            results.Add(text);
        }

        results.Should().AllBe("892479");
    }
}
