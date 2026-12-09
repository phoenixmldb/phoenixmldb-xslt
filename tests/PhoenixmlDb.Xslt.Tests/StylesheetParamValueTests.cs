using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A supplied stylesheet parameter (XSLT 3.0 §9.5): the value is converted to the declared type by the
/// function conversion rules (an xs:untypedAtomic is cast, no other value is), then checked; a value that
/// cannot be converted, or a sequence of the wrong length, is XTTE0590. The template and every global
/// read one value. An untyped value was kept as it was, and a value that could not be cast or an empty
/// value for a required one-item parameter gave no error. A node given by fn:transform from a stylesheet
/// arrived as the root element of its tree.
/// </summary>
public class StylesheetParamValueTests
{
    private const string Xsl = "http://www.w3.org/1999/XSL/Transform";
    private const string Source = "<a><x/><b n=\"1\">t</b></a>";
    private const string Ns = "xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" xmlns:f=\"urn:f\"";

    private static string Sheet(string param, string body, string extra = "") => $"""
        <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0" {Ns}>
          {param}
          {extra}
          <xsl:template match="."><xsl:sequence select="{body}"/></xsl:template>
        </xsl:stylesheet>
        """;

    // "<template's view>:<global's view>" of an xs:integer parameter.
    private static readonly string IntegerSheet = Sheet("<xsl:param name=\"p\" as=\"xs:integer\" select=\"0\"/>",
        "(($p instance of xs:integer) || '=' || $p) || ':' || $g",
        "<xsl:variable name=\"g\" select=\"($p instance of xs:integer) || '=' || $p\"/>");

    private static string Q(string s) => s.Replace("'", "''", StringComparison.Ordinal);

    private static string Text(object? v) => v switch
    {
        null => "",
        string s => s,
        System.Collections.IEnumerable items => string.Join(" ", items.Cast<object?>().Select(Text)),
        _ => v.ToString() ?? "",
    };

    // The result, or "CODE=<error code>" when the run raised an error.
    private static async Task<string> Outcome(Func<Task<string>> run)
    {
        try
        {
            return await run();
        }
#pragma warning disable CA1031 // the test records any error by its code
        catch (Exception e)
#pragma warning restore CA1031
        {
            var code = e switch
            {
                Engine.XsltException x => x.ErrorCode,
                PhoenixmlDb.XQuery.Execution.XQueryRuntimeException r => r.ErrorCode,
                _ => null,
            };
            return $"CODE={code ?? e.GetType().Name}";
        }
    }

    private static Task<string> FromXQuery(string sheet, string expr, string ret = "string-join($o ! string(), ' ')")
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new XsltTransformProvider();
        return Outcome(() => new XQueryFacade().EvaluateAsync(
            $"let $b := parse-xml('{Q(Source)}')/a/b let $o := transform(map {{ 'stylesheet-text': '{Q(sheet)}', "
            + $"'source-node': parse-xml('<r/>'), 'delivery-format': 'raw', 'stylesheet-params': map {{ QName('', 'p'): {expr} }} }})?output "
            + $"return {ret}"));
    }

    private static Task<string> FromXslt(string sheet, string expr, string ret = "string-join($o ! string(), ' ')") => Outcome(async () =>
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync($$"""
            <xsl:stylesheet xmlns:xsl="{{Xsl}}" version="3.0" {{Ns}}>
              <xsl:param name="inner" as="xs:string"/>
              <xsl:param name="source" as="xs:string"/>
              <xsl:template name="xsl:initial-template">
                <xsl:variable name="b" select="parse-xml($source)/a/b"/>
                <xsl:variable name="o" select="transform(map { 'stylesheet-text': $inner, 'source-node': parse-xml('&lt;r/&gt;'), 'delivery-format': 'raw', 'stylesheet-params': map { QName('', 'p'): {{expr}} } })?output"/>
                <xsl:sequence select="{{ret}}"/>
              </xsl:template>
            </xsl:stylesheet>
            """);
        t.SetParameter("inner", sheet);
        t.SetParameter("source", Source);
        return Text(await t.TransformToValueAsync(null));
    });

    // A value made by the engine: one item as itself, more as an array.
    private static async Task<object?> Produce(string expr)
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync($"""
            <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0" {Ns}>
              <xsl:template name="xsl:initial-template"><xsl:sequence select="{expr}"/></xsl:template>
            </xsl:stylesheet>
            """);
        var seq = await t.TransformToSequenceAsync((XdmSequence?)null);
        return seq.Count switch { 0 => null, 1 => seq[0], _ => seq.ToArray() };
    }

    private static Task<string> TreeRoute(string sheet, Action<XsltTransformer> set) => Outcome(async () =>
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync(sheet);
        set(t);
        return await t.TransformAsync("<r/>");
    });

    private static Task<string> RawNodeRoute(string sheet, Action<XsltTransformer> set) => Outcome(async () =>
    {
        var doc = (XdmNode)(await Produce("parse-xml('&lt;r/&gt;')"))!;
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync(sheet);
        set(t);
        return Text(await t.TransformToSequenceAsync(XdmSequence.OfNode(doc, doc.Store!)));
    });

    // ---- fn:transform from a stylesheet: a node parameter is the given node ----

    [Fact]
    public async Task A_node_parameter_given_by_fn_transform_from_a_stylesheet_is_the_given_node()
        => (await FromXslt(Sheet("<xsl:param name=\"p\"/>", "name($p) || '^' || name($p/..) || '#' || count($p/preceding-sibling::node())"), "$b"))
            .Should().Be("b^a#1");

    // An element that is not the root of its tree keeps its content and its parent: b of <a><x/><b n="1">t</b></a>.
    private static readonly string ContentSheet = Sheet("<xsl:param name=\"p\"/>",
        "string($p) || '|' || count($p/node()) || '|' || name($p/..)");

    [Fact]
    public async Task A_node_parameter_from_a_stylesheet_keeps_its_content_and_parent()
        => (await FromXslt(ContentSheet, "$b")).Should().Be("t|1|a");

    [Fact]
    public async Task A_node_parameter_from_a_query_keeps_its_content_and_parent()
        => (await FromXQuery(ContentSheet, "$b")).Should().Be("t|1|a");

    [Fact]
    public async Task A_parameter_node_returned_to_a_stylesheet_is_its_own_node()
        => (await FromXslt(Sheet("<xsl:param name=\"p\"/>", "$p"), "$b", "string(count($o) = 1 and $o is $b)")).Should().Be("true");

    // ---- an untyped value is cast to the declared type, on each way to supply it ----

    [Fact]
    public async Task An_untyped_value_from_an_XQuery_transform_is_cast_to_the_declared_type()
        => (await FromXQuery(IntegerSheet, "xs:untypedAtomic('5')")).Should().Be("true=5:true=5");

    [Fact]
    public async Task An_untyped_value_from_an_XSLT_transform_is_cast_to_the_declared_type()
        => (await FromXslt(IntegerSheet, "xs:untypedAtomic('5')")).Should().Be("true=5:true=5");

    [Fact]
    public async Task A_string_given_to_SetParameter_is_cast_to_the_declared_type()
        => (await TreeRoute(IntegerSheet, t => t.SetParameter("p", "5"))).Should().Be("true=5:true=5");

    [Fact]
    public async Task An_untyped_value_given_by_QName_is_cast_to_the_declared_type()
    {
        var value = await Produce("xs:untypedAtomic('5')");
        (await RawNodeRoute(IntegerSheet, t => t.SetParameter(new QName(NamespaceId.None, "p"), value))).Should().Be("true=5:true=5");
    }

    [Fact]
    public async Task An_untyped_value_is_cast_to_xs_double()
        => (await TreeRoute(Sheet("<xsl:param name=\"p\" as=\"xs:double\" select=\"0e0\"/>", "string($p instance of xs:double)"),
            t => t.SetParameter("p", "5"))).Should().Be("true");

    [Fact]
    public async Task Each_untyped_item_is_cast_for_a_sequence_type()
    {
        var value = await Produce("(xs:untypedAtomic('1'), xs:untypedAtomic('2'))");
        (await TreeRoute(Sheet("<xsl:param name=\"p\" as=\"xs:integer*\"/>", "count($p) || ':' || (every $i in $p satisfies $i instance of xs:integer) || ':' || sum($p)"),
            t => t.SetParameter("p", value))).Should().Be("2:true:3");
    }

    [Fact]
    public async Task A_parameter_with_no_declared_type_keeps_an_untyped_value()
        => (await TreeRoute(Sheet("<xsl:param name=\"p\"/>", "string($p instance of xs:untypedAtomic)"), t => t.SetParameter("p", "5")))
            .Should().Be("true");

    // ---- one value: the global initialization, a read only from a function, a second read ----

    [Fact]
    public async Task A_global_that_reads_the_parameter_before_the_template_sees_the_cast_value()
        => (await TreeRoute(Sheet("<xsl:param name=\"p\" as=\"xs:integer\" select=\"0\"/>", "$g",
            "<xsl:variable name=\"g\" select=\"string($p instance of xs:integer)\"/>"), t => t.SetParameter("p", "5"))).Should().Be("true");

    [Fact]
    public async Task A_parameter_read_only_from_a_function_is_the_cast_value()
        => (await TreeRoute(Sheet("<xsl:param name=\"p\" as=\"xs:integer\" select=\"0\"/>", "f:f()",
            "<xsl:function name=\"f:f\"><xsl:sequence select=\"($p instance of xs:integer) || '=' || $p\"/></xsl:function>"),
            t => t.SetParameter("p", "5"))).Should().Be("true=5");

    // An xs:string is not converted and is XTTE0590 when the parameter is read only from a function.
    [Fact]
    public async Task An_xs_string_read_only_from_a_function_is_XTTE0590()
        => (await TreeRoute(Sheet("<xsl:param name=\"p\" as=\"xs:integer\" select=\"0\"/>", "f:f()",
            "<xsl:function name=\"f:f\"><xsl:sequence select=\"($p instance of xs:integer) || '=' || $p\"/></xsl:function>"),
            t => t.SetParameter("p", (object)"abc"))).Should().Be("CODE=XTTE0590");

    // Each run of one transformer reads the value supplied for that run.
    [Fact]
    public async Task Each_run_of_one_transformer_takes_the_value_supplied_for_it()
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync(IntegerSheet);
        t.SetParameter("p", "5");
        var first = await Outcome(() => t.TransformAsync("<r/>"));
        t.SetParameter("p", "7");
        var second = await Outcome(() => t.TransformAsync("<r/>"));
        $"{first}|{second}".Should().Be("true=5:true=5|true=7:true=7");
    }

    // The declaration with the highest import precedence gives the type, also when it is read only from a function.
    // The main module has a file base URI, as a module that imports a file has.
    private static async Task<string> WithImport(string imported, string main, Action<XsltTransformer> set)
    {
        var dir = Path.Combine(Path.GetTempPath(), $"phx-param-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var file = Path.Combine(dir, "imported.xsl");
            await File.WriteAllTextAsync(file, $"""
                <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0" {Ns}>{imported}</xsl:stylesheet>
                """);
            return await Outcome(async () =>
            {
                var t = new XsltTransformer();
                await t.LoadStylesheetAsync($"""
                    <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0" {Ns}>
                      <xsl:import href="{new Uri(file).AbsoluteUri}"/>
                      {main}
                    </xsl:stylesheet>
                    """, new Uri(Path.Combine(dir, "main.xsl")));
                set(t);
                return await t.TransformAsync("<r/>");
            });
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    private const string ReadFromFunction =
        "<xsl:function name=\"f:f\"><xsl:sequence select=\"($p instance of xs:integer) || '=' || $p\"/></xsl:function>"
        + "<xsl:template match=\".\"><xsl:sequence select=\"f:f()\"/></xsl:template>";

    [Fact]
    public async Task A_parameter_that_overrides_an_imported_one_takes_its_own_type()
        => (await WithImport("<xsl:param name=\"p\" as=\"xs:string\" select=\"'s'\"/>",
            "<xsl:param name=\"p\" as=\"xs:integer\" select=\"0\"/>" + ReadFromFunction, t => t.SetParameter("p", "5")))
            .Should().Be("true=5");

    [Fact]
    public async Task An_xs_string_for_a_parameter_that_overrides_an_imported_one_is_XTTE0590()
        => (await WithImport("<xsl:param name=\"p\" as=\"xs:string\" select=\"'s'\"/>",
            "<xsl:param name=\"p\" as=\"xs:integer\" select=\"0\"/>" + ReadFromFunction, t => t.SetParameter("p", (object)"abc")))
            .Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_imported_parameter_is_cast_to_its_declared_type()
        => (await WithImport("<xsl:param name=\"p\" as=\"xs:integer\" select=\"0\"/>",
            "<xsl:template match=\".\"><xsl:sequence select=\"($p instance of xs:integer) || '=' || $p\"/></xsl:template>",
            t => t.SetParameter("p", "5"))).Should().Be("true=5");

    [Fact]
    public async Task A_parameter_read_twice_is_cast_once()
        => (await TreeRoute(Sheet("<xsl:param name=\"p\" as=\"xs:integer\" select=\"0\"/>",
            "string-join(($p, $p) ! (string(.) || '=' || (. instance of xs:integer)), ' ')"), t => t.SetParameter("p", "5")))
            .Should().Be("5=true 5=true");

    // ---- XTTE0590 ----

    [Fact]
    public async Task An_untyped_value_that_cannot_be_cast_is_XTTE0590_from_XQuery()
        => (await FromXQuery(IntegerSheet, "xs:untypedAtomic('abc')")).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_untyped_value_that_cannot_be_cast_is_XTTE0590_from_SetParameter()
        => (await TreeRoute(IntegerSheet, t => t.SetParameter("p", "abc"))).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_untyped_value_outside_the_range_of_xs_int_is_XTTE0590()
        => (await TreeRoute(Sheet("<xsl:param name=\"p\" as=\"xs:int\" select=\"0\"/>", "string($p)"), t => t.SetParameter("p", "99999999999")))
            .Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_empty_value_for_a_required_one_item_parameter_is_XTTE0590()
        => (await TreeRoute(Sheet("<xsl:param name=\"p\" as=\"xs:string\" required=\"yes\"/>", "count($p)"), t => t.SetParameter("p", (object?)null)))
            .Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_empty_array_for_a_required_one_item_parameter_is_XTTE0590()
        => (await RawNodeRoute(Sheet("<xsl:param name=\"p\" as=\"xs:string\" required=\"yes\"/>", "count($p)"), t => t.SetParameter("p", Array.Empty<object?>())))
            .Should().Be("CODE=XTTE0590");

    // ---- unchanged: an xs:string is not cast; an optional parameter takes the empty sequence ----

    [Fact]
    public async Task An_xs_string_from_an_XSLT_transform_is_not_cast()
        => (await FromXslt(IntegerSheet, "'5'")).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_xs_string_from_an_XQuery_transform_is_not_cast()
        => (await FromXQuery(IntegerSheet, "'abc'")).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_xs_string_given_as_an_object_is_not_cast()
        => (await TreeRoute(IntegerSheet, t => t.SetParameter("p", (object)"5"))).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_empty_value_for_an_optional_parameter_is_the_empty_sequence()
        => (await TreeRoute(Sheet("<xsl:param name=\"p\" as=\"xs:string?\" select=\"'D'\"/>", "string(count($p))"), t => t.SetParameter("p", (object?)null)))
            .Should().Be("0");
}
