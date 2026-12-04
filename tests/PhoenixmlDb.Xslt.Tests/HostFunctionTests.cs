using AwesomeAssertions;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

public sealed class HostFunctionTests
{
    private const string Uri = "urn:host";

    private static string Sheet(string select) => $$"""
        <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:h="urn:host" exclude-result-prefixes="#all">
          <xsl:output method="text"/>
          <xsl:template match="/"><xsl:value-of select="{{select}}"/></xsl:template>
        </xsl:stylesheet>
        """;

    private static XsltHostFunction Slug() => new(Uri, "slug", 1, a => a[0]?.ToString()?.ToUpperInvariant().Replace(' ', '-'));

    private static async Task<string> RunAsync(string select, bool register = true)
    {
        var t = new XsltTransformer();
        if (register) t.HostFunctions = [Slug()];
        await t.LoadStylesheetAsync(Sheet(select));
        return (await t.TransformAsync("<doc/>")).Trim();
    }

    [Fact]
    public async Task A_prefixed_call_reaches_the_host_function()
        => (await RunAsync("h:slug('Hello World')")).Should().Be("HELLO-WORLD");

    [Fact]
    public async Task The_expanded_name_reaches_the_host_function()
        => (await RunAsync("Q{urn:host}slug('A B')")).Should().Be("A-B");

    [Fact]
    public async Task An_unregistered_function_is_still_not_found()
    {
        var act = () => RunAsync("h:slug('x')", register: false);
        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("not found");
    }

    [Fact]
    public async Task A_wrong_arity_is_still_not_found()
    {
        var act = () => RunAsync("h:slug('x', 'y')");
        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("not found");
    }
}
