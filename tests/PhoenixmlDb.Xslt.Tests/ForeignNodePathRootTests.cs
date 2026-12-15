using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// fn:path and fn:root on a node of another transformation: a function item of the caller, passed to
/// fn:transform as a stylesheet parameter, gives a node of the caller's tree, which the called
/// transformation reads. The node's parent, siblings and namespace URIs are those of its own tree
/// (F&amp;O 3.1 §14.6.3 fn:path, §14.6.6 fn:root), not of the nodes of the called transformation that have
/// the same ids.
/// </summary>
public sealed class ForeignNodePathRootTests
{
    private const string Xsl = "http://www.w3.org/1999/XSL/Transform";
    private const string Plain = "<w><a><b>1</b><b>2</b></a></w>";
    private const string Namespaced = "<w xmlns='urn:x'><a><b>1</b><b>2</b></a></w>";

    private static string Sheet(string body) =>
        $"<xsl:stylesheet version='3.0' xmlns:xsl='{Xsl}' exclude-result-prefixes='#all'>{body}</xsl:stylesheet>";

    // The called stylesheet: $f is the caller's function item; `own` builds a tree of the run first.
    private static string Inner(string select, string own = "") =>
        Sheet("<xsl:output method='text'/><xsl:param name='f'/><xsl:template name='xsl:initial-template'>"
            + own + $"<xsl:value-of select=\"{select}\" separator=' '/></xsl:template>");

    // An XPath string literal in '...', then escaped for an XML attribute.
    private static string Literal(string s) => s.Replace("'", "''", StringComparison.Ordinal).Replace("&", "&amp;", StringComparison.Ordinal)
        .Replace("<", "&lt;", StringComparison.Ordinal).Replace("\"", "&quot;", StringComparison.Ordinal);

    // A stylesheet parses `xml`, makes $f (the a element of it) and calls fn:transform with $f.
    private static async Task<string> FromXslt(string xml, string inner)
    {
        var outer = Sheet("<xsl:output method='text'/><xsl:template name='xsl:initial-template'>"
            + $"<xsl:variable name='d' select=\"parse-xml('{Literal(xml)}')\"/>"
            + "<xsl:variable name='f' select='function() { $d/*/* }'/>"
            + $"<xsl:value-of select=\"transform(map{{'stylesheet-text': '{Literal(inner)}', 'delivery-format': 'serialized', 'initial-template': QName('{Xsl}', 'initial-template'), 'stylesheet-params': map{{QName('', 'f'): $f}}}})?output\"/></xsl:template>");
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(outer);
        return await transformer.TransformAsync((string?)null);
    }

    // The same from a query.
    private static async Task<string> FromXQuery(string xml, string inner)
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new XsltTransformProvider();
        static string Q(string s) => s.Replace("&", "&amp;", StringComparison.Ordinal).Replace("'", "''", StringComparison.Ordinal);
        var xq = $"let $d := parse-xml('{Q(xml)}') let $f := function() {{ $d/*/* }} "
            + $"return transform(map {{ 'stylesheet-text': '{Q(inner)}', 'delivery-format': 'serialized', 'initial-template': QName('{Xsl}', 'initial-template'), 'stylesheet-params': map {{ QName('', 'f'): $f }} }})?output";
        return await new PhoenixmlDb.XQuery.XQueryFacade().EvaluateAsync(xq);
    }

    [Fact]
    public async Task Path_of_a_node_of_the_caller_is_its_path_in_its_own_tree()
        => (await FromXslt(Plain, Inner("path($f()/*[2])"))).Should().Be("/Q{}w[1]/Q{}a[1]/Q{}b[2]");

    [Fact]
    public async Task Root_of_a_node_of_the_caller_is_its_document()
        => (await FromXslt(Plain, Inner("root($f()) instance of document-node(), name(root($f())/*[1])"))).Should().Be("true w");

    [Fact]
    public async Task Path_and_root_with_no_argument_read_the_context_node_in_its_own_tree()
        => (await FromXslt(Plain, Inner("$f()/*[2]/path(), $f()/root() instance of document-node()"))).Should().Be("/Q{}w[1]/Q{}a[1]/Q{}b[2] true");

    [Fact]
    public async Task Path_of_a_node_of_the_caller_has_the_namespaces_of_its_own_tree()
        => (await FromXslt(Namespaced, Inner("path($f()/*[2])"))).Should().Be("/Q{urn:x}w[1]/Q{urn:x}a[1]/Q{urn:x}b[2]");

    [Fact]
    public async Task Path_and_root_of_a_node_of_a_calling_query()
        => (await FromXQuery(Plain, Inner("path($f()/*[2]), name(root($f())/*[1])"))).Should().Be("/Q{}w[1]/Q{}a[1]/Q{}b[2] w");

    [Fact]
    public async Task Path_and_root_of_a_node_of_the_run_itself_are_unchanged()
    {
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(Sheet("<xsl:output method='text'/><xsl:template name='xsl:initial-template'>"
            + $"<xsl:variable name='d' select=\"parse-xml('{Literal(Plain)}')\"/>"
            + "<xsl:value-of select='path($d/*/*/*[2]), name(root($d/*/*)/*[1])' separator=' '/></xsl:template>"));
        (await transformer.TransformAsync((string?)null)).Should().Be("/Q{}w[1]/Q{}a[1]/Q{}b[2] w");
    }

    // The called run has a tree of its own, so the ids of the caller's nodes are also ids of its nodes.
    [Fact]
    public async Task Path_and_root_do_not_give_a_node_of_the_called_run_with_the_same_id()
    {
        var own = "<xsl:variable name='t' select=\"parse-xml('" + Literal("<v>" + string.Concat(Enumerable.Repeat("<u><y/></u>", 12)) + "</v>") + "')\"/>";
        (await FromXslt(Plain, Inner("count($t//*), name(root($f())/*[1]), path($f()/*[2])", own)))
            .Should().Be("25 w /Q{}w[1]/Q{}a[1]/Q{}b[2]");
    }
}
