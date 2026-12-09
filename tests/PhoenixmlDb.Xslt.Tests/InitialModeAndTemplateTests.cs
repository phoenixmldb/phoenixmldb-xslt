using System.Collections;
using AwesomeAssertions;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// The initial mode when none is requested is the stylesheet's default mode (XSLT 3.0 §2.3.3) on
/// every route: the raw, initial-item and streamed routes took
/// the unnamed mode. The template run when none is named is <c>xsl:initial-template</c>, in the XSLT
/// namespace, and only when no initial match selection is supplied: a template named
/// <c>initial-template</c> in any namespace was run, also before a supplied selection.
/// </summary>
public class InitialModeAndTemplateTests
{
    private const string Xsl = "http://www.w3.org/1999/XSL/Transform";

    // Every item matches in both modes; the result says which mode ran.
    private const string DefaultModeM = $"""
        <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0" default-mode="m">
          <xsl:mode name="m"/>
          <xsl:template match="." mode="#unnamed"><xsl:sequence select="'MODE-UNNAMED'"/></xsl:template>
          <xsl:template match="."><xsl:sequence select="'MODE-M'"/></xsl:template>
        </xsl:stylesheet>
        """;

    private static async Task<XsltTransformer> Load(string stylesheet)
    {
        var t = new XsltTransformer();
        await t.LoadStylesheetAsync(stylesheet);
        return t;
    }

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
            return "ERROR " + e.Message;
        }
    }

    // The raw route (a sequence result with no source, applying templates to a selection).
    [Fact]
    public async Task The_raw_route_starts_in_the_default_mode()
    {
        var t = await Load(DefaultModeM);
        t.SetInitialModeSelect("'s'");
        var result = await Outcome(async () => Text(await t.TransformToSequenceAsync((PhoenixmlDb.Xdm.XdmSequence?)null)));
        result.Should().Contain("MODE-M").And.NotContain("UNNAMED");
    }

    // The initial-item route (the source is an atomic value).
    [Fact]
    public async Task The_initial_item_route_starts_in_the_default_mode()
    {
        var t = await Load(DefaultModeM);
        var result = await Outcome(() => t.TransformAsync(PhoenixmlDb.Xdm.XdmSequence.OfAtomics("x")));
        result.Should().Contain("MODE-M").And.NotContain("UNNAMED");
    }

    // The tree route already took the default mode (unchanged).
    [Fact]
    public async Task The_tree_route_starts_in_the_default_mode()
    {
        var t = await Load(DefaultModeM);
        var result = await Outcome(() => t.TransformAsync("<r/>"));
        result.Should().Contain("MODE-M").And.NotContain("UNNAMED");
    }

    // fn:transform from XQuery with an initial match selection and no initial mode. Guard: the XQuery
    // provider runs it on the tree route, which already took the default mode.
    [Fact]
    public async Task A_transform_from_XQuery_with_a_match_selection_starts_in_the_default_mode()
    {
        PhoenixmlDb.XQuery.Functions.TransformFunction.Provider ??= new XsltTransformProvider();
        var stylesheet = DefaultModeM.Replace("'", "''", StringComparison.Ordinal);
        var result = await Outcome(() => new PhoenixmlDb.XQuery.XQueryFacade().EvaluateAsync(
            $"string-join(transform(map {{ 'stylesheet-text': '{stylesheet}', 'initial-match-selection': parse-xml('<r/>'), "
            + "'delivery-format': 'raw' })?output ! string(), ' ')"));
        result.Should().Contain("MODE-M").And.NotContain("UNNAMED");
    }

    // A requested mode the stylesheet does not have is XTDE0045 on every route; only the tree route
    // checked it, and the raw and initial-item routes ran.
    [Fact]
    public async Task A_requested_mode_the_stylesheet_does_not_have_is_XTDE0045_on_every_route()
    {
        async Task<XsltTransformer> Nope()
        {
            var t = await Load(DefaultModeM);
            t.SetInitialMode("nope");
            return t;
        }
        var tree = await Outcome(async () => await (await Nope()).TransformAsync("<r/>"));
        var raw = await Outcome(async () =>
        {
            var t = await Nope();
            t.SetInitialModeSelect("'s'");
            return Text(await t.TransformToSequenceAsync((PhoenixmlDb.Xdm.XdmSequence?)null));
        });
        var item = await Outcome(async () => await (await Nope()).TransformAsync(PhoenixmlDb.Xdm.XdmSequence.OfAtomics("x")));
        string Code(string outcome) => outcome.Contains("XTDE0045", StringComparison.Ordinal) ? "XTDE0045" : "[" + outcome + "]";
        $"{Code(tree)}|{Code(raw)}|{Code(item)}".Should().Be("XTDE0045|XTDE0045|XTDE0045");
    }

    // #unnamed asks for the unnamed mode.
    [Fact]
    public async Task The_unnamed_token_is_the_unnamed_mode()
    {
        var t = await Load(DefaultModeM);
        t.SetInitialMode("#unnamed");
        var result = await Outcome(async () => Text(await t.TransformToValueAsync("<r/>")));
        result.Should().Contain("MODE-UNNAMED");
    }

    // A direct engine caller that gives the #default or #unnamed token as the initial mode gets that
    // mode: the tree route looked up a mode with the token as its name.
    [Fact]
    public async Task The_mode_tokens_given_to_the_engine_are_modes_on_the_tree_route()
    {
        var engine = new Engine.XsltTransformEngine((await CompiledStylesheet.CompileAsync(DefaultModeM)).Stylesheet);
        async Task<string> With(string token) => await Outcome(() => engine.TransformAsync("<r/>", new Engine.XsltTransformOptions
        {
            InitialMode = new PhoenixmlDb.Core.QName(PhoenixmlDb.Core.NamespaceId.None, token),
            HasSourceDocument = true,
        }));
        var byDefault = await With("#default");
        var unnamed = await With("#unnamed");
        $"{byDefault.Contains("MODE-M", StringComparison.Ordinal)}|{unnamed.Contains("MODE-UNNAMED", StringComparison.Ordinal)}"
            .Should().Be("True|True", $"#default gave [{byDefault}], #unnamed gave [{unnamed}]");
    }

    // The streamed route: the default mode is streamable, so the reader is streamed.
    [Fact]
    public async Task A_streamable_default_mode_streams_a_reader()
    {
        var stylesheet = $"""
            <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0" default-mode="m">
              <xsl:mode name="m" streamable="yes"/>
              <xsl:template match="/" mode="#unnamed"><u>MODE-UNNAMED</u></xsl:template>
              <xsl:template match="/"><o>MODE-M</o></xsl:template>
            </xsl:stylesheet>
            """;
        var engine = new Engine.XsltTransformEngine((await CompiledStylesheet.CompileAsync(stylesheet)).Stylesheet);
        using var reader = System.Xml.XmlReader.Create(new StringReader("<r/>"), new System.Xml.XmlReaderSettings { Async = true });
        using var output = new StringWriter();
        var result = await Outcome(async () =>
        {
            await engine.TransformAsync(reader, output, new Engine.XsltTransformOptions());
            return output.ToString();
        });
        result.Should().Contain("MODE-M").And.NotContain("UNNAMED");
    }

    // An accumulator named only in use-accumulators of the default mode (no xsl:mode for the unnamed
    // mode) applies to the source (XSLT 3.0 §18.2.2: the initial mode names the accumulators).
    [Fact]
    public async Task The_accumulators_of_the_default_mode_apply_to_the_source()
    {
        var t = await Load($"""
            <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0" default-mode="m">
              <xsl:accumulator name="a" initial-value="0">
                <xsl:accumulator-rule match="x" select="$value + 1"/>
              </xsl:accumulator>
              <xsl:mode name="m" use-accumulators="a"/>
              <xsl:template match="/"><xsl:apply-templates select="//x[last()]"/></xsl:template>
              <xsl:template match="x"><xsl:sequence select="'COUNT-' || accumulator-before('a')"/></xsl:template>
            </xsl:stylesheet>
            """);
        var result = await Outcome(() => t.TransformAsync("<r><x/><x/></r>"));
        result.Should().Contain("COUNT-2");
    }

    // A template named initial-template in no namespace is not run by default.
    [Fact]
    public async Task A_template_named_initial_template_in_no_namespace_is_not_run_by_default()
    {
        var t = await Load($"""
            <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0">
              <xsl:template name="initial-template"><xsl:sequence select="'AUTO'"/></xsl:template>
            </xsl:stylesheet>
            """);
        var result = await Outcome(() => t.TransformAsync((string?)null));
        result.Should().NotContain("AUTO");
    }

    // xsl:initial-template is run by default on the tree, raw and streamed routes.
    [Fact]
    public async Task The_xsl_initial_template_is_run_by_default()
    {
        const string stylesheet = $"""
            <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0">
              <xsl:template name="xsl:initial-template"><xsl:sequence select="'AUTO'"/></xsl:template>
            </xsl:stylesheet>
            """;
        var tree = await Outcome(async () => await (await Load(stylesheet)).TransformAsync((string?)null));
        var raw = await Outcome(async () => Text(await (await Load(stylesheet)).TransformToValueAsync(null)));
        $"{tree.Contains("AUTO", StringComparison.Ordinal)}|{raw.Contains("AUTO", StringComparison.Ordinal)}".Should().Be("True|True");
    }

    // A supplied initial match selection is applied; xsl:initial-template is not run.
    [Fact]
    public async Task A_supplied_initial_match_selection_comes_before_xsl_initial_template()
    {
        var t = await Load($"""
            <xsl:stylesheet xmlns:xsl="{Xsl}" version="3.0">
              <xsl:template name="xsl:initial-template"><xsl:sequence select="'AUTO'"/></xsl:template>
              <xsl:template match="."><xsl:sequence select="'SELECTED'"/></xsl:template>
            </xsl:stylesheet>
            """);
        t.SetInitialModeSelect("'s'");
        var result = await Outcome(() => t.TransformAsync((string?)null));
        result.Should().Contain("SELECTED").And.NotContain("AUTO");
    }
}
