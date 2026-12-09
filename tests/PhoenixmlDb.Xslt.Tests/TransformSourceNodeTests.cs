using System.Collections;
using AwesomeAssertions;
using PhoenixmlDb.XQuery;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// fn:transform with source-node (F&amp;O 3.1): the node is the initial match selection and the root of its
/// tree the global context item. The node was serialized and parsed again: templates were applied to a
/// new document node, the global context item was that new document, the node had no ancestors or
/// siblings, and a node the transformation returned was a copy. A node of the caller's tree that the
/// transformation returns is now the caller's own node. A supplied match selection is not streamed: with
/// a streamable mode the placeholder input was streamed in its place.
/// </summary>
public class TransformSourceNodeTests
{
    private const string Xsl = "http://www.w3.org/1999/XSL/Transform";
    private const string Source = "<a><x/><b n=\"1\">t</b></a>";

    // "B|<name(*) of the global context item>|<preceding siblings>" when the b rule runs first.
    private const string Report = "$g || '|' || count(preceding-sibling::*)";

    private static string Inner(string bBody, string extra = "") => $"""
        <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0">
          {extra}
          <xsl:variable name="g" select="string(name(*))"/>
          <xsl:template match="/"><xsl:sequence select="'ROOT|' || {Report}"/></xsl:template>
          <xsl:template match="b"><xsl:sequence select="{bBody}"/></xsl:template>
          <xsl:template match="*"><xsl:sequence select="'OTHER|' || {Report}"/></xsl:template>
        </xsl:stylesheet>
        """;

    private const string TextRule = "'B|' || " + Report;

    private static string Quoted(string stylesheet) => stylesheet.Replace("'", "''", StringComparison.Ordinal);

    private static string Text(object? value) => value switch
    {
        null => "",
        string s => s,
        IEnumerable items => string.Join(" ", items.Cast<object?>().Select(Text)),
        _ => value.ToString() ?? "",
    };

    private static async Task<string> Outcome(Func<Task<string>> run)
    {
        try
        {
            return await run();
        }
#pragma warning disable CA1031 // the test records any error by its message
        catch (Exception e)
#pragma warning restore CA1031
        {
            return "ERROR " + e.Message.Split('\n')[0];
        }
    }

    private static Task<string> XQuery(string query)
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new XsltTransformProvider();
        return Outcome(() => new XQueryFacade().EvaluateAsync(query));
    }

    // The XQuery call: $b is /a/b of the source; $o is ?output.
    private static string XQueryCall(string stylesheet, string delivery, string ret, string options = "")
        => $"let $b := parse-xml('{Source}')/a/b "
            + $"let $o := transform(map {{ 'stylesheet-text': '{Quoted(stylesheet)}', 'source-node': $b, 'delivery-format': '{delivery}'{options} }})?output "
            + $"return {ret}";

    private const string Strings = "string-join($o ! string(), ' ')";

    // The XSLT call: transform() from a stylesheet, with the same $b, $o and return expression.
    private static async Task<string> FromXslt(string stylesheet, string delivery, string ret)
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync($$"""
            <xsl:stylesheet xmlns:xsl="{{Xsl}}" version="3.0" xmlns:xs="http://www.w3.org/2001/XMLSchema">
              <xsl:param name="inner" as="xs:string"/>
              <xsl:param name="source" as="xs:string"/>
              <xsl:template name="xsl:initial-template">
                <xsl:variable name="b" select="parse-xml($source)/a/b"/>
                <xsl:variable name="o" select="transform(map { 'stylesheet-text': $inner, 'source-node': $b, 'delivery-format': '{{delivery}}' })?output"/>
                <xsl:sequence select="{{ret}}"/>
              </xsl:template>
            </xsl:stylesheet>
            """);
        t.SetParameter("inner", stylesheet);
        t.SetParameter("source", Source);
        return Text(await t.TransformToValueAsync(null));
    }

    [Fact]
    public async Task The_XQuery_transform_starts_at_the_source_node_with_its_root_as_global_context()
        => (await XQuery(XQueryCall(Inner(TextRule), "document", Strings))).Should().Be("B|a|1");

    [Fact]
    public async Task The_XQuery_raw_transform_returns_the_source_node_itself()
    {
        var text = await XQuery(XQueryCall(Inner(TextRule), "raw", Strings));
        var same = await XQuery(XQueryCall(Inner("."), "raw", "string(count($o) = 1 and $o is $b)"));
        $"{text}|{same}".Should().Be("B|a|1|true");
    }

    [Fact]
    public async Task The_XSLT_transform_starts_at_the_source_node_with_its_root_as_global_context()
        => (await Outcome(() => FromXslt(Inner(TextRule), "document", Strings))).Should().Be("B|a|1");

    [Fact]
    public async Task The_XSLT_raw_transform_returns_the_source_node_itself()
    {
        var text = await Outcome(() => FromXslt(Inner(TextRule), "raw", Strings));
        var same = await Outcome(() => FromXslt(Inner("."), "raw", "string(count($o) = 1 and $o is $b)"));
        $"{text}|{same}".Should().Be("B|a|1|true");
    }

    // The returned node is in the caller's tree: its parent and its root are the caller's.
    [Fact]
    public async Task A_returned_source_node_has_the_caller_s_parent_and_root()
        => (await XQuery(XQueryCall(Inner("."), "raw", "string(($o/.. is $b/..) and (root($o) is root($b)))"))).Should().Be("true");

    // An attribute and a text node of the source tree come back as the caller's nodes too.
    [Fact]
    public async Task A_returned_attribute_and_text_node_are_the_caller_s_nodes()
        => (await XQuery(XQueryCall(Inner("(@n, text())"), "raw",
            "string(count($o) = 2 and $o[1] is $b/@n and $o[2] is $b/text())"))).Should().Be("true");

    // A node the transformation builds from the source is a new node, not the caller's.
    [Fact]
    public async Task A_copy_made_by_the_transformation_is_not_the_caller_s_node()
        => (await XQuery(XQueryCall(Inner("copy-of(.)"), "raw",
            "string(count($o) = 1 and not($o is $b) and deep-equal($o, $b))"))).Should().Be("true");

    // A node parameter from the source tree and the start node are in one tree in the transformation.
    [Fact]
    public async Task A_node_parameter_from_the_source_tree_is_in_the_start_node_s_tree()
    {
        var stylesheet = Inner("string(.. is $p/..)", "<xsl:param name=\"p\"/>");
        (await XQuery(XQueryCall(stylesheet, "raw", Strings, ", 'stylesheet-params': map { QName('', 'p'): $b/../x }")))
            .Should().Be("true");
    }

    // A document node as source-node: the "/" rule, and that document is the global context item (unchanged).
    [Fact]
    public async Task A_document_node_as_source_node_is_unchanged()
        => (await XQuery($"transform(map {{ 'stylesheet-text': '{Quoted(Inner(TextRule))}', 'source-node': parse-xml('{Source}'), "
            + "'delivery-format': 'raw' })?output ! string()")).Should().Be("ROOT|a|0");

    // source-location (no source-node) is unchanged.
    [Fact]
    public async Task A_source_location_is_unchanged()
    {
        var file = Path.Combine(Path.GetTempPath(), $"phx-source-node-{Guid.NewGuid():N}.xml");
        await File.WriteAllTextAsync(file, Source);
        try
        {
            (await XQuery($"transform(map {{ 'stylesheet-text': '{Quoted(Inner(TextRule))}', 'source-location': '{new Uri(file).AbsoluteUri}', "
                + "'delivery-format': 'raw' })?output ! string()")).Should().Be("ROOT|a|0");
        }
        finally
        {
            File.Delete(file);
        }
    }

    // The XSLT API with a node sequence keeps its own rule: the node is the global context item (unchanged).
    [Fact]
    public async Task The_API_with_a_node_sequence_is_unchanged()
    {
        var producer = new XsltTransformer();
        await producer.LoadStylesheetAsync($"""
            <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0">
              <xsl:template name="xsl:initial-template"><xsl:sequence select="parse-xml('{Source.Replace("<", "&lt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal)}')/a/b"/></xsl:template>
            </xsl:stylesheet>
            """);
        var seq = await producer.TransformToSequenceAsync((PhoenixmlDb.Xdm.XdmSequence?)null);
        var b = (PhoenixmlDb.Xdm.Nodes.XdmNode)seq[0]!;
        var consumer = new XsltTransformer();
        await consumer.LoadStylesheetAsync(Inner(TextRule));
        var text = Text(await consumer.TransformToSequenceAsync(seq));
        var self = new XsltTransformer();
        await self.LoadStylesheetAsync(Inner("."));
        var same = ReferenceEquals((await self.TransformToSequenceAsync(seq))[0], b);
        $"{text}|{same}".Should().Be("B||1|True");
    }

    // Raw delivery with source-node, a stylesheet parameter and post-process gives what the same call gives with
    // initial-match-selection and no source-node.
    [Fact]
    public async Task Raw_delivery_with_source_node_applies_parameters_and_post_process_as_without_it()
    {
        var stylesheet = $"""
            <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0">
              <xsl:param name="p"/>
              <xsl:template match="b"><xsl:sequence select="'B|' || $p"/></xsl:template>
            </xsl:stylesheet>
            """;
        string Call(string start) => $"let $b := parse-xml('{Source}')/a/b "
            + $"return transform(map {{ 'stylesheet-text': '{Quoted(stylesheet)}', {start}, 'delivery-format': 'raw', "
            + "'stylesheet-params': map { QName('', 'p'): 'v' }, "
            + "'post-process': function($uri, $value) { $uri || ':' || string-join($value ! string(), ' ') } })?output";
        var withSourceNode = await XQuery(Call("'source-node': $b"));
        var withSelection = await XQuery(Call("'initial-match-selection': $b"));
        $"{withSourceNode}|{withSelection}".Should().Be("output:B|v|output:B|v");
    }

    private static string Streamable(string bBody) => $"""
        <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0">
          <xsl:mode streamable="yes"/>
          <xsl:template match="/"><xsl:sequence select="'ROOT'"/></xsl:template>
          <xsl:template match="b"><xsl:sequence select="{bBody}"/></xsl:template>
        </xsl:stylesheet>
        """;

    // A streamable mode with source-node: templates are applied to the node; the placeholder input was streamed.
    [Fact]
    public async Task A_streamable_mode_applies_templates_to_the_source_node()
        => (await XQuery(XQueryCall(Streamable("'B'"), "raw", Strings))).Should().Be("B");

    // The same with initial-match-selection.
    [Fact]
    public async Task A_streamable_mode_applies_templates_to_the_initial_match_selection()
        => (await XQuery($"transform(map {{ 'stylesheet-text': '{Quoted(Streamable("'B'"))}', "
            + $"'initial-match-selection': parse-xml('{Source}')/a/b, 'delivery-format': 'raw' }})?output ! string()")).Should().Be("B");
}
