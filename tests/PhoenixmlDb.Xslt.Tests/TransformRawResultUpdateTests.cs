using PhoenixmlDb.XQuery;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// An element that fn:transform returns under delivery-format 'raw' has no parent (XsltTransformProvider
/// takes it out of the wrapper it is parsed in, and the wrapper no longer lists it): an insert before it is XUDY0029,
/// as for any node with no parent, and it is its own root.
/// </summary>
public class TransformRawResultUpdateTests
{
    private const string Sheet = """
        <xsl:stylesheet xmlns:xsl="http://www.w3.org/1999/XSL/Transform" version="3.0">
          <xsl:template name="xsl:initial-template"><a/></xsl:template>
        </xsl:stylesheet>
        """;

    [Fact]
    public async Task An_insert_before_a_raw_result_element_is_XUDY0029()
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new XsltTransformProvider();
        var store = new XdmDocumentStore();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile($$"""
            let $r := transform(map {
                'stylesheet-text' : '{{Sheet.Replace("'", "''", StringComparison.Ordinal)}}',
                'delivery-format' : 'raw'
              })?output
            return insert node <x/> before $r
            """);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var code = "no error";
        try
        {
            await foreach (var _ in compiled.ExecutionPlan!.ExecuteAsync(engine.CreateContext())) { }
        }
        catch (XQueryRuntimeException r)
        {
            code = r.ErrorCode;
        }
        catch (PhoenixmlDb.XQuery.Functions.XQueryException q)
        {
            code = q.ErrorCode;
        }
        Assert.Equal("XUDY0029", code);
    }

    [Fact]
    public async Task A_raw_result_element_is_its_own_root()
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new XsltTransformProvider();
        var store = new XdmDocumentStore();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile($$"""
            let $r := transform(map {
                'stylesheet-text' : '{{Sheet.Replace("'", "''", StringComparison.Ordinal)}}',
                'delivery-format' : 'raw'
              })?output
            return string(empty($r/..) and root($r) is $r)
            """);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<string>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(engine.CreateContext()))
            items.Add(item?.ToString() ?? "");
        Assert.Equal("true", string.Join(" ", items));
    }
}
