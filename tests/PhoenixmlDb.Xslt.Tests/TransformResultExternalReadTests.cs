using PhoenixmlDb.XQuery.Security;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// fn:transform called from a query parses its result under the calling query's resource policy, as
/// fn:parse-xml does: an external DTD named by the result is read only as that policy allows, and with
/// no policy nothing outside the result text is read. The DTD here gives the element r the attribute a.
/// </summary>
public sealed class TransformResultExternalReadTests : IDisposable
{
    private readonly string _dir = ResourcePolicy.CanonicalPath(Directory.CreateTempSubdirectory("phx-result-reads").FullName);
    private readonly ITestOutputHelper _output;

    public TransformResultExternalReadTests(ITestOutputHelper output)
    {
        _output = output;
        File.WriteAllText(Path.Combine(_dir, "x.dtd"), "<!ATTLIST r a CDATA \"1\">");
    }

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string DtdUri => new Uri(Path.Combine(_dir, "x.dtd")).AbsoluteUri;

    private static ResourcePolicy DtdNoFiles => ResourcePolicy.CreateBuilder().AllowDtdProcessing().Build();

    private ResourcePolicy DtdAndFolder => ResourcePolicy.CreateBuilder().AllowReadFrom("file", pathPrefix: _dir).AllowDtdProcessing().Build();

    private ResourcePolicy FolderNoDtd => ResourcePolicy.CreateBuilder().AllowReadFrom("file", pathPrefix: _dir).Build();

    private static string Quote(string s) => "'" + s.Replace("'", "''", StringComparison.Ordinal) + "'";

    private string Stylesheet(bool doctype) => $"""
        <xsl:stylesheet xmlns:xsl="http://www.w3.org/1999/XSL/Transform" version="3.0">
          <xsl:output method="xml"{(doctype ? $" doctype-system=\"{DtdUri}\"" : "")}/>
          <xsl:template match="/"><r/></xsl:template>
        </xsl:stylesheet>
        """;

    private string Transform(bool doctype) =>
        $"string(transform(map{{'stylesheet-text': {Quote(Stylesheet(doctype))}, 'source-node': parse-xml('<x/>')}})?output/r/@a)";

    /// <summary>"result " + the value, or "code=" + the error code; the full text goes to the test output.</summary>
    private async Task<string> Query(string query, ResourcePolicy? policy)
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new XsltTransformProvider();
        string outcome, detail;
        try
        {
            outcome = "result " + (await new PhoenixmlDb.XQuery.XQueryFacade { ResourcePolicy = policy }.EvaluateAsync(query)).Trim();
            detail = outcome;
        }
#pragma warning disable CA1031 // the error is the outcome under test
        catch (Exception e)
#pragma warning restore CA1031
        {
            var code = "(none)";
            for (var x = e; x is not null; x = x.InnerException)
            {
                if (x is PhoenixmlDb.XQuery.Execution.XQueryRuntimeException r) { code = r.ErrorCode; break; }
                if (x is PhoenixmlDb.XQuery.Functions.XQueryException q) { code = q.ErrorCode; break; }
            }
            outcome = "code=" + code;
            detail = $"{outcome} {e.GetType().Name}: {e.Message}";
        }
        _output.WriteLine(detail.Replace(_dir, "{tmp}", StringComparison.Ordinal));
        return outcome;
    }

    private static void Check(string expected, string actual)
    {
        // Assert.Fail prints the whole text; Assert.Equal would cut it.
        if (expected != actual) Assert.Fail("expected: " + expected + "\nactual: " + actual);
    }

    [Fact]
    public async Task A_result_with_no_doctype_parses_with_no_policy()
        => Check("result ", await Query(Transform(doctype: false), null));

    [Fact]
    public async Task A_result_with_no_doctype_parses_under_a_policy()
        => Check("result ", await Query(Transform(doctype: false), DtdNoFiles));

    [Fact]
    public async Task With_no_policy_the_external_dtd_of_a_result_is_not_read()
        => Check("result ", await Query(Transform(doctype: true), null));

    [Fact]
    public async Task A_policy_that_allows_no_files_refuses_the_external_dtd_of_a_result()
        => Check("code=FODC0006", await Query(Transform(doctype: true), DtdNoFiles));

    [Fact]
    public async Task A_policy_without_dtd_processing_does_not_read_the_external_dtd_of_a_result()
        => Check("result ", await Query(Transform(doctype: true), FolderNoDtd));

    [Fact]
    public async Task Parse_xml_reads_the_same_dtd_from_an_allowed_folder()
        => Check("result 1", await Query($"string(parse-xml('<!DOCTYPE r SYSTEM \"{DtdUri}\"><r/>')/r/@a)", DtdAndFolder));

    [Fact]
    public async Task Parse_xml_refuses_the_same_dtd_under_a_policy_that_allows_no_files()
        => Check("code=FODC0006", await Query($"string(parse-xml('<!DOCTYPE r SYSTEM \"{DtdUri}\"><r/>')/r/@a)", DtdNoFiles));
}
