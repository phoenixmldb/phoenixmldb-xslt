using AwesomeAssertions;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A stylesheet function called by a function reference, a partial application, fn:for-each or fn:apply
/// converts its arguments as a static call does (XPath 3.1 §3.1.5.2; XSLT 3.0 §10.3.2): a node given to
/// as="xs:anyAtomicType" is atomized, and an argument with a number of items the declared type does not
/// allow is XPTY0004. These calls bound a node to xs:anyAtomicType, and bound two items or the empty
/// sequence to a one-item type such as item(), element() or xs:anyAtomicType; fn:apply also skipped the
/// count for every other type, as xs:string, map(*) and function(*).
/// </summary>
public class DynamicCallConversionTests
{
    private const string Head = """<xsl:stylesheet xmlns:xsl="http://www.w3.org/1999/XSL/Transform" version="3.0" xmlns:xs="http://www.w3.org/2001/XMLSchema" xmlns:array="http://www.w3.org/2005/xpath-functions/array" xmlns:f="urn:f" exclude-result-prefixes="#all">""";

    private const string Node5 = "parse-xml('<a>5</a>')/a";
    private const string TwoElements = "(parse-xml('<r><a/><a/></r>')/r/a)";

    // "<instance of the type>=<string value>".
    private static string Report(string type) => $"($v instance of {type}) || '=' || string-join($v ! string(), ' ')";

    // "<count> <instance of the type>"; for arrays and maps, which have no string value.
    private static string CountReport(string type) => $"count($v) || ' ' || ($v instance of {type})";

    private static string Call(string route, string arg) => route switch
    {
        "static" => $"f:f({arg})",
        "dynamic" => $"let $g := f:f#1 return $g({arg})",
        "partial" => $"f:f(?)({arg})",
        "for-each" => $"for-each({arg}, f:f#1)",
        "apply" => $"apply(f:f#1, [{arg}])",
        _ => throw new ArgumentException(route, nameof(route)),
    };

    // type "" declares no as= (the default item()*).
    private static string Sheet(string type, string body, string select)
        => Head + $"""<xsl:function name="f:f" as="item()*"><xsl:param name="v"{(type.Length == 0 ? "" : $" as=\"{type}\"")}/><xsl:sequence select="{body}"/></xsl:function>"""
            + $"""<xsl:template name="xsl:initial-template"><xsl:sequence select="{System.Net.WebUtility.HtmlEncode(select)}"/></xsl:template></xsl:stylesheet>""";

    private static string Text(object? v) => v switch
    {
        null => "",
        string s => s,
        System.Collections.IEnumerable items => string.Join(" ", items.Cast<object?>().Select(Text)),
        _ => v.ToString() ?? "",
    };

    private static string? CodeOf(Exception e) => e switch
    {
        XsltException x => x.ErrorCode,
        PhoenixmlDb.XQuery.Execution.XQueryRuntimeException r => r.ErrorCode,
        PhoenixmlDb.XQuery.Functions.XQueryException q => q.ErrorCode,
        _ => null,
    };

    // The result as text, or "CODE=<code>" for an error, at compile time or at run time.
    private static async Task<string> Run(string sheet)
    {
        try
        {
            var t = new XsltTransformer();
            await t.LoadStylesheetAsync(sheet);
            return Text(await t.TransformToValueAsync(null));
        }
#pragma warning disable CA1031 // an error with a code is the result; any other error fails the test
        catch (Exception e) when (CodeOf(e) is { } code)
#pragma warning restore CA1031
        {
            return "CODE=" + code;
        }
    }

    private static Task<string> Bind(string route, string type, string arg)
        => Run(Sheet(type, Report(type), Call(route, arg)));

    private static Task<string> Count(string route, string type, string arg)
        => Run(Sheet(type, CountReport(type.Length == 0 ? "item()*" : type), Call(route, arg)));

    [Theory]
    [InlineData("dynamic", "xs:anyAtomicType", Node5, "true=5")]
    [InlineData("partial", "xs:anyAtomicType", Node5, "true=5")]
    [InlineData("for-each", "xs:anyAtomicType", Node5, "true=5")]
    [InlineData("apply", "xs:anyAtomicType", Node5, "true=5")]
    [InlineData("dynamic", "xs:anyAtomicType", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("partial", "xs:anyAtomicType", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("apply", "xs:anyAtomicType", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("dynamic", "xs:anyAtomicType", "()", "CODE=XPTY0004")]
    [InlineData("partial", "xs:anyAtomicType", "()", "CODE=XPTY0004")]
    [InlineData("apply", "xs:anyAtomicType", "()", "CODE=XPTY0004")]
    [InlineData("dynamic", "item()", "()", "CODE=XPTY0004")]
    [InlineData("partial", "item()", "()", "CODE=XPTY0004")]
    [InlineData("apply", "item()", "()", "CODE=XPTY0004")]
    [InlineData("dynamic", "item()", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("partial", "item()", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("apply", "item()", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("dynamic", "element()", TwoElements, "CODE=XPTY0004")]
    [InlineData("partial", "element()", TwoElements, "CODE=XPTY0004")]
    [InlineData("apply", "element()", TwoElements, "CODE=XPTY0004")]
    [InlineData("apply", "node()", "()", "CODE=XPTY0004")]
    [InlineData("apply", "map(*)", "()", "CODE=XPTY0004")]
    [InlineData("apply", "array(*)", "()", "CODE=XPTY0004")]
    [InlineData("apply", "function(*)", "()", "CODE=XPTY0004")]
    [InlineData("apply", "xs:gYear", "()", "CODE=XPTY0004")]
    [InlineData("apply", "xs:NMTOKEN", "()", "CODE=XPTY0004")]
    [InlineData("apply", "xs:string", "()", "CODE=XPTY0004")]
    [InlineData("apply", "xs:string", "(1, 2)", "CODE=XPTY0004")]
    public async Task A_call_by_reference_converts_the_argument_as_a_static_call_does(string route, string type, string arg, string expected)
        => (await Bind(route, type, arg)).Should().Be(expected);

    // ---- Unchanged ----

    [Theory]
    // A static call: the same result before the change.
    [InlineData("static", "xs:anyAtomicType", Node5, "true=5")]
    [InlineData("static", "xs:anyAtomicType", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("static", "xs:anyAtomicType", "()", "CODE=XPTY0004")]
    [InlineData("static", "item()", "()", "CODE=XPTY0004")]
    [InlineData("static", "item()", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("static", "element()", TwoElements, "CODE=XPTY0004")]
    [InlineData("static", "node()", "()", "CODE=XPTY0004")]
    [InlineData("static", "map(*)", "()", "CODE=XPTY0004")]
    [InlineData("static", "array(*)", "()", "CODE=XPTY0004")]
    [InlineData("static", "function(*)", "()", "CODE=XPTY0004")]
    [InlineData("static", "xs:gYear", "()", "CODE=XPTY0004")]
    [InlineData("static", "xs:NMTOKEN", "()", "CODE=XPTY0004")]
    [InlineData("static", "xs:string", "()", "CODE=XPTY0004")]
    [InlineData("static", "xs:string", "(1, 2)", "CODE=XPTY0004")]
    // A function reference and a partial application checked these already.
    [InlineData("dynamic", "node()", "()", "CODE=XPTY0004")]
    [InlineData("partial", "node()", "()", "CODE=XPTY0004")]
    [InlineData("dynamic", "map(*)", "()", "CODE=XPTY0004")]
    [InlineData("partial", "map(*)", "()", "CODE=XPTY0004")]
    [InlineData("dynamic", "array(*)", "()", "CODE=XPTY0004")]
    [InlineData("partial", "array(*)", "()", "CODE=XPTY0004")]
    [InlineData("dynamic", "function(*)", "()", "CODE=XPTY0004")]
    [InlineData("partial", "function(*)", "()", "CODE=XPTY0004")]
    [InlineData("dynamic", "xs:gYear", "()", "CODE=XPTY0004")]
    [InlineData("partial", "xs:gYear", "()", "CODE=XPTY0004")]
    [InlineData("dynamic", "xs:NMTOKEN", "()", "CODE=XPTY0004")]
    [InlineData("partial", "xs:NMTOKEN", "()", "CODE=XPTY0004")]
    [InlineData("dynamic", "xs:string", "()", "CODE=XPTY0004")]
    [InlineData("partial", "xs:string", "()", "CODE=XPTY0004")]
    [InlineData("dynamic", "xs:string", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("partial", "xs:string", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("static", "xs:integer", "()", "CODE=XPTY0004")]
    [InlineData("dynamic", "xs:integer", "()", "CODE=XPTY0004")]
    [InlineData("partial", "xs:integer", "()", "CODE=XPTY0004")]
    [InlineData("apply", "xs:integer", "()", "CODE=XPTY0004")]
    // The conversion of the typed atomic types, on every route.
    [InlineData("dynamic", "xs:integer", "xs:untypedAtomic('5')", "true=5")]
    [InlineData("partial", "xs:integer", "xs:untypedAtomic('5')", "true=5")]
    [InlineData("for-each", "xs:integer", "xs:untypedAtomic('5')", "true=5")]
    [InlineData("apply", "xs:integer", "xs:untypedAtomic('5')", "true=5")]
    [InlineData("dynamic", "xs:integer", "xs:untypedAtomic('abc')", "CODE=XPTY0004")]
    [InlineData("partial", "xs:integer", "xs:untypedAtomic('abc')", "CODE=XPTY0004")]
    [InlineData("for-each", "xs:integer", "xs:untypedAtomic('abc')", "CODE=XPTY0004")]
    [InlineData("apply", "xs:integer", "xs:untypedAtomic('abc')", "CODE=XPTY0004")]
    [InlineData("dynamic", "xs:integer", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("partial", "xs:integer", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("apply", "xs:integer", "(1, 2)", "CODE=XPTY0004")]
    [InlineData("dynamic", "xs:integer", Node5, "true=5")]
    [InlineData("partial", "xs:integer", Node5, "true=5")]
    [InlineData("for-each", "xs:integer", Node5, "true=5")]
    [InlineData("apply", "xs:integer", Node5, "true=5")]
    [InlineData("dynamic", "xs:integer", "1.5", "CODE=XPTY0004")]
    [InlineData("partial", "xs:integer", "1.5", "CODE=XPTY0004")]
    [InlineData("for-each", "xs:integer", "1.5", "CODE=XPTY0004")]
    [InlineData("apply", "xs:integer", "1.5", "CODE=XPTY0004")]
    [InlineData("dynamic", "xs:gYear", "xs:untypedAtomic('2026Z')", "true=2026Z")]
    [InlineData("partial", "xs:gYear", "xs:untypedAtomic('2026Z')", "true=2026Z")]
    [InlineData("for-each", "xs:gYear", "xs:untypedAtomic('2026Z')", "true=2026Z")]
    [InlineData("apply", "xs:gYear", "xs:untypedAtomic('2026Z')", "true=2026Z")]
    [InlineData("dynamic", "xs:string", "xs:anyURI('u')", "true=u")]
    [InlineData("partial", "xs:string", "xs:anyURI('u')", "true=u")]
    [InlineData("for-each", "xs:string", "xs:anyURI('u')", "true=u")]
    [InlineData("apply", "xs:string", "xs:anyURI('u')", "true=u")]
    [InlineData("dynamic", "xs:string", "xs:untypedAtomic('s')", "true=s")]
    [InlineData("partial", "xs:string", "xs:untypedAtomic('s')", "true=s")]
    [InlineData("for-each", "xs:string", "xs:untypedAtomic('s')", "true=s")]
    [InlineData("apply", "xs:string", "xs:untypedAtomic('s')", "true=s")]
    [InlineData("dynamic", "xs:double", "1", "true=1")]
    [InlineData("partial", "xs:double", "1", "true=1")]
    [InlineData("for-each", "xs:double", "1", "true=1")]
    [InlineData("apply", "xs:double", "1", "true=1")]
    [InlineData("dynamic", "xs:integer?", "()", "true=")]
    [InlineData("partial", "xs:integer?", "()", "true=")]
    [InlineData("apply", "xs:integer?", "()", "true=")]
    public async Task A_call_by_reference_keeps_the_conversions_it_had(string route, string type, string arg, string expected)
        => (await Bind(route, type, arg)).Should().Be(expected);

    [Theory]
    // An array or a map is one item, whatever its members.
    [InlineData("static", "array(*)", "[1, 2]", "1 true")]
    [InlineData("dynamic", "array(*)", "[1, 2]", "1 true")]
    [InlineData("partial", "array(*)", "[1, 2]", "1 true")]
    [InlineData("for-each", "array(*)", "[1, 2]", "1 true")]
    [InlineData("apply", "array(*)", "[1, 2]", "1 true")]
    [InlineData("static", "array(*)", "[]", "1 true")]
    [InlineData("dynamic", "array(*)", "[]", "1 true")]
    [InlineData("partial", "array(*)", "[]", "1 true")]
    [InlineData("for-each", "array(*)", "[]", "1 true")]
    [InlineData("apply", "array(*)", "[]", "1 true")]
    [InlineData("static", "map(*)", "map{'a':1,'b':2}", "1 true")]
    [InlineData("dynamic", "map(*)", "map{'a':1,'b':2}", "1 true")]
    [InlineData("partial", "map(*)", "map{'a':1,'b':2}", "1 true")]
    [InlineData("for-each", "map(*)", "map{'a':1,'b':2}", "1 true")]
    [InlineData("apply", "map(*)", "map{'a':1,'b':2}", "1 true")]
    // Counts the declared type allows.
    [InlineData("static", "item()+", TwoElements, "2 true")]
    [InlineData("dynamic", "item()+", TwoElements, "2 true")]
    [InlineData("partial", "item()+", TwoElements, "2 true")]
    [InlineData("apply", "item()+", TwoElements, "2 true")]
    [InlineData("static", "element()", "parse-xml('<r><a/></r>')/r/a", "1 true")]
    [InlineData("dynamic", "element()", "parse-xml('<r><a/></r>')/r/a", "1 true")]
    [InlineData("partial", "element()", "parse-xml('<r><a/></r>')/r/a", "1 true")]
    [InlineData("for-each", "element()", "parse-xml('<r><a/></r>')/r/a", "1 true")]
    [InlineData("apply", "element()", "parse-xml('<r><a/></r>')/r/a", "1 true")]
    [InlineData("static", "xs:string", "substring('abcdef', 2, 3)", "1 true")]
    [InlineData("dynamic", "xs:string", "substring('abcdef', 2, 3)", "1 true")]
    [InlineData("partial", "xs:string", "substring('abcdef', 2, 3)", "1 true")]
    [InlineData("for-each", "xs:string", "substring('abcdef', 2, 3)", "1 true")]
    [InlineData("apply", "xs:string", "substring('abcdef', 2, 3)", "1 true")]
    [InlineData("static", "empty-sequence()", "()", "0 true")]
    [InlineData("dynamic", "empty-sequence()", "()", "0 true")]
    [InlineData("partial", "empty-sequence()", "()", "0 true")]
    [InlineData("apply", "empty-sequence()", "()", "0 true")]
    [InlineData("static", "", "(1, 2)", "2 true")]
    [InlineData("dynamic", "", "(1, 2)", "2 true")]
    [InlineData("partial", "", "(1, 2)", "2 true")]
    [InlineData("apply", "", "(1, 2)", "2 true")]
    [InlineData("static", "item()*", "()", "0 true")]
    [InlineData("dynamic", "item()*", "()", "0 true")]
    [InlineData("partial", "item()*", "()", "0 true")]
    [InlineData("apply", "item()*", "()", "0 true")]
    public async Task A_count_the_declared_type_allows_is_bound(string route, string type, string arg, string expected)
        => (await Count(route, type, arg)).Should().Be(expected);

    [Theory]
    // The members of an array that fn:apply passes, from other array constructors.
    [InlineData("array(*)", "parse-json('[[1,2]]')", "1 true")]
    [InlineData("array(*)", "array:append([], [1, 2])", "1 true")]
    [InlineData("xs:integer+", "array:append([], (1, 2))", "2 true")]
    public async Task Apply_passes_each_member_as_one_argument(string type, string array, string expected)
        => (await Run(Sheet(type, CountReport(type), $"apply(f:f#1, {array})"))).Should().Be(expected);
}
