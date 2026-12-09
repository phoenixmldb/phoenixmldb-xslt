using AwesomeAssertions;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// An untyped value bound to a declared atomic type (XSLT 3.0 §9.3, §9.2.1, §10.3.2; XPath 3.1 §3.1.5.2):
/// the value is cast to the type, as `cast as` casts it, and a value the cast rejects is a type error with
/// the code of the binding: XTTE0570 for a variable and xsl:with-param, XTTE0590 for a parameter, XTTE0600
/// for a parameter's default value, XPTY0004 for a stylesheet function's argument. The engine parsed the
/// text itself: " true " and "yes" became false, "1,000" became 1000, an integer past the range of long and
/// the text "abc" for xs:gYear were kept, and a value it could not convert was bound untyped with no error.
/// Two items for a one-item xs:string were joined into one string.
/// </summary>
public class UntypedConversionTests
{
    private const string Head = """<xsl:stylesheet xmlns:xsl="http://www.w3.org/1999/XSL/Transform" version="3.0" xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:f="urn:f" exclude-result-prefixes="#all">""";

    private static string U(string text) => $"xs:untypedAtomic('{text.Replace("'", "''", StringComparison.Ordinal)}')";

    // "<instance of the type>=<value>".
    private static string Report(string type) => $"($v instance of {type}) || '=' || string-join($v ! string(), ' ')";

    private static string Sheet(string site, string type, string text)
    {
        var r = Report(type);
        var u = U(text);
        var body = site switch
        {
            "local-variable" => $"""<xsl:template name="xsl:initial-template"><xsl:variable name="v" as="{type}" select="{u}"/><xsl:sequence select="{r}"/></xsl:template>""",
            "global-variable" => $"""<xsl:variable name="v" as="{type}" select="{u}"/><xsl:template name="xsl:initial-template"><xsl:sequence select="{r}"/></xsl:template>""",
            "global-param-default" => $"""<xsl:param name="v" as="{type}" select="{u}"/><xsl:template name="xsl:initial-template"><xsl:sequence select="{r}"/></xsl:template>""",
            "call-template-param" => $"""<xsl:template name="xsl:initial-template"><xsl:call-template name="t"><xsl:with-param name="v" select="{u}"/></xsl:call-template></xsl:template><xsl:template name="t"><xsl:param name="v" as="{type}"/><xsl:sequence select="{r}"/></xsl:template>""",
            "apply-templates-param" => $"""<xsl:template name="xsl:initial-template"><xsl:apply-templates select="parse-xml('&lt;r/&gt;')/r" mode="m"><xsl:with-param name="v" select="{u}"/></xsl:apply-templates></xsl:template><xsl:template match="r" mode="m"><xsl:param name="v" as="{type}"/><xsl:sequence select="{r}"/></xsl:template>""",
            "tunnel-param" => $"""<xsl:template name="xsl:initial-template"><xsl:call-template name="mid"><xsl:with-param name="v" select="{u}" tunnel="yes"/></xsl:call-template></xsl:template><xsl:template name="mid"><xsl:call-template name="t"/></xsl:template><xsl:template name="t"><xsl:param name="v" as="{type}" tunnel="yes"/><xsl:sequence select="{r}"/></xsl:template>""",
            "template-param-default" => $"""<xsl:template name="xsl:initial-template"><xsl:call-template name="t"/></xsl:template><xsl:template name="t"><xsl:param name="v" as="{type}" select="{u}"/><xsl:sequence select="{r}"/></xsl:template>""",
            "with-param-as" => $"""<xsl:template name="xsl:initial-template"><xsl:call-template name="t"><xsl:with-param name="v" as="{type}" select="{u}"/></xsl:call-template></xsl:template><xsl:template name="t"><xsl:param name="v"/><xsl:sequence select="{r}"/></xsl:template>""",
            "function-param" => $"""<xsl:function name="f:f" as="item()*"><xsl:param name="v" as="{type}"/><xsl:sequence select="{r}"/></xsl:function><xsl:template name="xsl:initial-template"><xsl:sequence select="f:f({u})"/></xsl:template>""",
            "iterate-param" => $"""<xsl:template name="xsl:initial-template"><xsl:iterate select="1"><xsl:param name="v" as="{type}" select="{u}"/><xsl:sequence select="{r}"/></xsl:iterate></xsl:template>""",
            "template-result" => $"""<xsl:template name="r" as="{type}"><xsl:value-of select="'{text}'"/></xsl:template><xsl:template name="xsl:initial-template"><xsl:variable name="v" as="item()*"><xsl:call-template name="r"/></xsl:variable><xsl:sequence select="{r}"/></xsl:template>""",
            "function-result" => $"""<xsl:function name="f:r" as="{type}"><xsl:value-of select="'{text}'"/></xsl:function><xsl:template name="xsl:initial-template"><xsl:variable name="v" select="f:r()"/><xsl:sequence select="{r}"/></xsl:template>""",
            "evaluate-result" => $"""<xsl:template name="xsl:initial-template"><xsl:variable name="v" as="item()*"><xsl:evaluate xpath="&quot;{u}&quot;" as="{type}"/></xsl:variable><xsl:sequence select="{r}"/></xsl:template>""",
            _ => throw new ArgumentException(site),
        };
        return Head + body + "</xsl:stylesheet>";
    }

    private static string Text(object? v) => v switch
    {
        null => "",
        string s => s,
        System.Collections.IEnumerable items => string.Join(" ", items.Cast<object?>().Select(Text)),
        _ => v.ToString() ?? "",
    };

    private static string? CodeOf(Exception? e) => e switch
    {
        XsltException x => x.ErrorCode,
        PhoenixmlDb.XQuery.Execution.XQueryRuntimeException r => r.ErrorCode,
        null => null,
        _ => e.GetType().Name,
    };

    // The result, or "CODE=<code>" (with " INNER=<code>" when asked and there is an inner exception).
    private static async Task<string> Outcome(Func<Task<string>> run, bool inner = false)
    {
        try
        {
            return await run();
        }
#pragma warning disable CA1031 // the test records any error by its code
        catch (Exception e)
#pragma warning restore CA1031
        {
            var innerCode = inner ? CodeOf(e.InnerException) : null;
            return $"CODE={CodeOf(e)}{(innerCode is null ? "" : " INNER=" + innerCode)}";
        }
    }

    private static Task<string> Run(string site, string type, string text, bool inner = false) => Outcome(async () =>
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync(Sheet(site, type, text));
        return Text(await t.TransformToValueAsync(null));
    }, inner);

    private static Task<string> RunSheet(string sheet, string? source = null) => Outcome(async () =>
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync(sheet);
        return source is null ? Text(await t.TransformToValueAsync(null)) : (await t.TransformAsync(source)).Trim();
    });

    // ---- A value the cast rejects is the binding's type error ----

    [Fact]
    public async Task An_untyped_value_a_local_variable_cannot_take_is_XTTE0570_with_the_cast_error_inside()
        => (await Run("local-variable", "xs:integer", "abc", inner: true)).Should().Be("CODE=XTTE0570 INNER=FORG0001");

    [Fact]
    public async Task An_untyped_value_a_called_template_parameter_cannot_take_is_XTTE0590()
        => (await Run("call-template-param", "xs:integer", "abc")).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_untyped_value_an_applied_template_parameter_cannot_take_is_XTTE0590()
        => (await Run("apply-templates-param", "xs:integer", "abc")).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_untyped_value_a_tunnel_parameter_cannot_take_is_XTTE0590()
        => (await Run("tunnel-param", "xs:integer", "abc")).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_untyped_default_a_template_parameter_cannot_take_is_XTTE0600()
        => (await Run("template-param-default", "xs:integer", "abc")).Should().Be("CODE=XTTE0600");

    [Fact]
    public async Task An_untyped_value_an_iterate_parameter_cannot_take_is_XTTE0600()
        => (await Run("iterate-param", "xs:integer", "abc")).Should().Be("CODE=XTTE0600");

    [Fact]
    public async Task An_untyped_argument_a_function_parameter_cannot_take_is_XPTY0004()
        => (await Run("function-param", "xs:integer", "abc", inner: true)).Should().Be("CODE=XPTY0004 INNER=FORG0001");

    [Fact]
    public async Task An_untyped_argument_a_function_parameter_of_a_type_derived_from_string_cannot_take_is_XPTY0004()
        => (await Run("function-param", "xs:NMTOKEN", "a b")).Should().Be("CODE=XPTY0004");

    // ---- xsl:with-param with its own as= ----

    [Fact]
    public async Task An_untyped_value_is_converted_to_the_type_of_the_with_param()
        => (await Run("with-param-as", "xs:integer", "5")).Should().Be("true=5");

    [Fact]
    public async Task An_untyped_value_the_with_param_cannot_take_is_XTTE0570()
        => (await Run("with-param-as", "xs:integer", "abc")).Should().Be("CODE=XTTE0570");

    private static string WithParamAs(string type, string select) => Head + $"""<xsl:template name="xsl:initial-template"><xsl:call-template name="t"><xsl:with-param name="v" as="{type}" select="{select}"/></xsl:call-template></xsl:template><xsl:template name="t"><xsl:param name="v"/><xsl:sequence select="{Report(type)}"/></xsl:template></xsl:stylesheet>""";

    [Fact]
    public async Task An_integer_is_promoted_to_the_double_of_the_with_param()
        => (await RunSheet(WithParamAs("xs:double", "1"))).Should().Be("true=1");

    [Fact]
    public async Task A_URI_is_promoted_to_the_string_of_the_with_param()
        => (await RunSheet(WithParamAs("xs:string", "xs:anyURI('u')"))).Should().Be("true=u");

    [Fact]
    public async Task A_decimal_for_the_integer_of_the_with_param_is_XTTE0570()
        => (await RunSheet(WithParamAs("xs:integer", "1.5"))).Should().Be("CODE=XTTE0570");

    // ---- The cast's lexical rules ----

    [Fact]
    public async Task An_untyped_boolean_with_spaces_around_it_is_true()
        => (await Run("local-variable", "xs:boolean", " true ")).Should().Be("true=true");

    [Fact]
    public async Task An_untyped_yes_is_not_a_boolean()
        => (await Run("local-variable", "xs:boolean", "yes")).Should().Be("CODE=XTTE0570");

    [Fact]
    public async Task An_untyped_boolean_in_capitals_is_not_a_boolean()
        => (await Run("call-template-param", "xs:boolean", "TRUE")).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_untyped_decimal_with_a_group_separator_is_not_a_decimal()
        => (await Run("local-variable", "xs:decimal", "1,000")).Should().Be("CODE=XTTE0570");

    [Fact]
    public async Task An_untyped_decimal_in_parentheses_is_not_a_decimal()
        => (await Run("call-template-param", "xs:decimal", "(5)")).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_untyped_integer_past_the_range_of_long_is_an_integer()
        => (await Run("function-param", "xs:integer", "99999999999999999999")).Should().Be("true=99999999999999999999");

    [Fact]
    public async Task An_untyped_year_that_is_not_a_year_is_XTTE0590()
        => (await Run("call-template-param", "xs:gYear", "abc")).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_untyped_year_of_two_digits_is_not_a_year()
        => (await Run("local-variable", "xs:gYear", "26")).Should().Be("CODE=XTTE0570");

    [Fact]
    public async Task An_untyped_year_is_a_year_for_a_function_parameter()
        => (await Run("function-param", "xs:gYear", "2026Z")).Should().Be("true=2026Z");

    [Fact]
    public async Task An_untyped_URI_is_a_URI_for_a_function_parameter()
        => (await Run("function-param", "xs:anyURI", "http://example.com/a")).Should().Be("true=http://example.com/a");

    [Fact]
    public async Task An_untyped_hexBinary_is_a_hexBinary_for_a_function_parameter()
        => (await Run("function-param", "xs:hexBinary", "0A")).Should().Be("true=0A");

    // ---- Two items for a one-item type ----

    private static string Join(string type) => Head + $"""<xsl:template name="xsl:initial-template"><xsl:call-template name="t"><xsl:with-param name="v" select="('a','b')"/></xsl:call-template></xsl:template><xsl:template name="t"><xsl:param name="v" as="{type}"/><xsl:sequence select="count($v) || '=' || string-join($v, '|')"/></xsl:template></xsl:stylesheet>""";

    [Fact]
    public async Task Two_strings_for_one_xs_string_are_XTTE0590_not_joined()
        => (await RunSheet(Join("xs:string"))).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task Two_strings_for_an_optional_xs_string_are_XTTE0590_not_joined()
        => (await RunSheet(Join("xs:string?"))).Should().Be("CODE=XTTE0590");

    // ---- A static parameter supplied as text ----

    private static Task<string> Static(string asAttribute, string type) => Outcome(async () =>
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync(Head + $"""<xsl:param name="v"{asAttribute} static="yes" required="yes"/><xsl:template name="xsl:initial-template"><xsl:sequence select="{Report(type)}"/></xsl:template></xsl:stylesheet>""",
            staticParams: new Dictionary<string, string> { ["v"] = "99999999999999999999" });
        return Text(await t.TransformToValueAsync(null));
    });

    [Fact]
    public async Task A_static_integer_past_the_range_of_long_is_an_integer()
        => (await Static(" as=\"xs:integer\"", "xs:integer")).Should().Be("true=99999999999999999999");

    [Fact]
    public async Task A_static_integer_past_the_range_of_long_with_no_declared_type_stays_an_integer()
        => (await Static("", "xs:integer")).Should().Be("true=99999999999999999999");

    // ---- Streamed templates ----

    private const string StreamedTunnel = Head + """
        <xsl:mode streamable="yes"/>
        <xsl:template match="/"><xsl:apply-templates select="r"><xsl:with-param name="v" select="xs:untypedAtomic('abc')" tunnel="yes"/></xsl:apply-templates></xsl:template>
        <xsl:template match="r"><xsl:param name="v" as="xs:integer" tunnel="yes"/><xsl:value-of select="($v instance of xs:integer) || '=' || $v"/></xsl:template>
        </xsl:stylesheet>
        """;

    private const string StreamedDefault = Head + """
        <xsl:mode streamable="yes"/>
        <xsl:template match="/"><xsl:apply-templates select="r"/></xsl:template>
        <xsl:template match="r"><xsl:param name="v" as="xs:integer" select="xs:untypedAtomic('abc')"/><xsl:value-of select="($v instance of xs:integer) || '=' || $v"/></xsl:template>
        </xsl:stylesheet>
        """;

    [Fact]
    public async Task An_untyped_tunnel_value_a_streamed_template_cannot_take_is_XTTE0590()
        => (await RunSheet(StreamedTunnel, "<r/>")).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task An_untyped_default_a_streamed_template_cannot_take_is_XTTE0600()
        => (await RunSheet(StreamedDefault, "<r/>")).Should().Be("CODE=XTTE0600");

    // ---- Unchanged: values the cast takes, and sites that already gave their code ----

    [Fact]
    public async Task An_untyped_integer_for_a_local_variable_is_an_integer()
        => (await Run("local-variable", "xs:integer", "5")).Should().Be("true=5");

    [Fact]
    public async Task An_untyped_zero_is_false()
        => (await Run("local-variable", "xs:boolean", "0")).Should().Be("true=false");

    [Fact]
    public async Task An_untyped_decimal_with_a_sign_is_a_decimal()
        => (await Run("call-template-param", "xs:decimal", "+5")).Should().Be("true=5");

    [Fact]
    public async Task An_untyped_year_with_a_time_zone_is_a_year_for_a_local_variable()
        => (await Run("local-variable", "xs:gYear", "2026-05:00")).Should().Be("true=2026-05:00");

    [Fact]
    public async Task An_untyped_value_a_global_variable_cannot_take_is_XTTE0570()
        => (await Run("global-variable", "xs:integer", "abc")).Should().Be("CODE=XTTE0570");

    [Fact]
    public async Task An_untyped_default_a_global_parameter_cannot_take_is_XTTE0590()
        => (await Run("global-param-default", "xs:integer", "abc")).Should().Be("CODE=XTTE0590");

    [Fact]
    public async Task Text_a_template_result_cannot_take_is_XTTE0505()
        => (await Run("template-result", "xs:double", "hello")).Should().Be("CODE=XTTE0505");

    [Fact]
    public async Task Text_a_function_result_cannot_take_is_XTTE0780()
        => (await Run("function-result", "xs:integer", "abc")).Should().Be("CODE=XTTE0780");

    [Fact]
    public async Task An_untyped_value_an_evaluate_result_cannot_take_is_XPTY0004()
        => (await Run("evaluate-result", "xs:integer", "abc")).Should().Be("CODE=XPTY0004");
}
