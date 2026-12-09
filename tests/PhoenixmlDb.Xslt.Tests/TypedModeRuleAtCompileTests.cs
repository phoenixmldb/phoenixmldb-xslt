using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xslt.Ast;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// The provisions of XSLT 3.0 §6.6.1 for a mode with typed="strict" or typed="lax" (XTSE3105,
/// and a first-step element name that the schemas declare matched as schema-element(E)) are
/// applied when the stylesheet is compiled, with the schemas of that compile. They were applied
/// by the first transformation that took its source as a string, with the schemas of that
/// transformer: the other entry points matched by name until then, and XTSE3105 was reported
/// only there.
/// </summary>
public sealed class TypedModeRuleAtCompileTests
{
    private const string Stylesheet = """
        <xsl:stylesheet xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:xs="http://www.w3.org/2001/XMLSchema" version="3.0">
          <xsl:import-schema>
            <xs:schema><xs:element name="e" type="xs:decimal"/></xs:schema>
          </xsl:import-schema>
          <xsl:output method="text"/>
          <xsl:mode typed="TYPED"/>
          <xsl:template name="main">
            <xsl:variable name="valid" as="element()"><e xsl:validation="strict">2.5</e></xsl:variable>
            <xsl:variable name="other" as="element()"><e xsl:type="xs:string">x</e></xsl:variable>
            <xsl:apply-templates select="$valid, $other"/>
          </xsl:template>
          <xsl:template match="e">[declared]</xsl:template>
          <xsl:template match="*:e" priority="-1">[other]</xsl:template>
        </xsl:stylesheet>
        """;

    private const string StylesheetWithAStringTypedElement = """
        <xsl:stylesheet xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:xs="http://www.w3.org/2001/XMLSchema" version="3.0">
          <xsl:import-schema>
            <xs:schema><xs:element name="e" type="xs:decimal"/></xs:schema>
          </xsl:import-schema>
          <xsl:output method="text"/>
          <xsl:mode typed="strict"/>
          <xsl:template name="main">
            <xsl:variable name="other" as="element()"><e xsl:type="xs:string">x</e></xsl:variable>
            <xsl:apply-templates select="$other"/>
          </xsl:template>
          <xsl:template match="e">[declared]</xsl:template>
          <xsl:template match="*:e" priority="-1">[other]</xsl:template>
        </xsl:stylesheet>
        """;

    private const string StrictModeWithAnUndeclaredName = """
        <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform"><xsl:mode typed="strict"/>
          <xsl:template match="e">x</xsl:template></xsl:stylesheet>
        """;

    /// <summary>&lt;x/&gt; in <paramref name="store"/>: ids 1 (document) and 2 (x).</summary>
    private static XdmDocument SourceX(XdmInMemoryStore store)
    {
        var docId = store.NextId();
        var xId = store.NextId();
        store.Register(new XdmDocument
        {
            StringValueResolver = store.StringValueResolver,
            Id = docId, Document = new DocumentId(1), Children = [xId], DocumentElement = xId,
        });
        store.Register(new XdmElement
        {
            StringValueResolver = store.StringValueResolver,
            Id = xId, Document = new DocumentId(1), Namespace = NamespaceId.None, LocalName = "x", Children = [], Attributes = [],
            NamespaceDeclarations = [], Parent = docId,
        });
        return (XdmDocument)store.GetNode(docId)!;
    }

    /// <summary>The stylesheet that the transformations of <paramref name="transformer"/> share.</summary>
    private static XsltStylesheet SharedStylesheet(XsltTransformer transformer)
    {
        var field = typeof(XsltTransformer).GetField("_compiled",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        field.Should().NotBeNull("the transformer keeps its compiled stylesheet in this field");
        var compiled = field!.GetValue(transformer) as CompiledStylesheet;
        compiled.Should().NotBeNull("the stylesheet is loaded");
        return compiled!.Stylesheet;
    }

    [Theory]
    [InlineData("strict")]
    [InlineData("lax")]
    public async Task A_typed_mode_matches_by_declaration_when_the_first_transformation_takes_a_node(string typed)
    {
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(Stylesheet.Replace("TYPED", typed, StringComparison.Ordinal));
        transformer.SetInitialTemplate("main");
        var store = new XdmInMemoryStore();

        (await transformer.TransformAsync(XdmSequence.OfNode(SourceX(store), store))).Trim()
            .Should().Be("[declared][other]", "a typed mode matches by declaration on every entry point");
    }

    [Fact]
    public async Task A_strict_typed_mode_with_an_undeclared_name_does_not_load()
    {
        var act = () => new XsltTransformer().LoadStylesheetAsync(StrictModeWithAnUndeclaredName);

        (await act.Should().ThrowAsync<XsltException>("XTSE3105 is a static error"))
            .Which.Message.Should().Contain("XTSE3105");
    }

    [Fact]
    public async Task A_transformation_leaves_the_compiled_typed_pattern_as_it_is()
    {
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(Stylesheet.Replace("TYPED", "strict", StringComparison.Ordinal));
        var steps = SharedStylesheet(transformer).Templates
            .Select(t => t.Match)
            .OfType<PathPattern>()
            .Single(p => p.Steps[0].NodeTest is PhoenixmlDb.XQuery.Ast.NameTest { IsNamespaceWildcard: false })
            .Steps;
        var step = steps[0];
        transformer.SetInitialTemplate("main");

        (await transformer.TransformAsync((string?)null!)).Should().Be("[declared][other]");

        steps[0].Should().BeSameAs(step, "the compiled stylesheet is shared by its transformations");
        step.HasTypeTest.Should().BeTrue("the rule was applied at compile time");
    }

    [Fact]
    public async Task A_provider_set_after_the_compile_does_not_change_the_typed_rule()
    {
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync(StylesheetWithAStringTypedElement);
        transformer.SchemaProvider = XsltTransformer.CreateDefaultSchemaProvider();
        transformer.SetInitialTemplate("main");

        (await transformer.TransformAsync((string?)null!)).Should().Be("[other]",
            "the typed rule is fixed at compile time, and the provider of the transformation has no declaration that the element matches");
    }

    [Fact]
    public void An_engine_for_a_parsed_stylesheet_reports_XTSE3105_before_it_runs()
    {
        var stylesheet = new StylesheetParser(new XQueryExpressionParser()).Parse(StrictModeWithAnUndeclaredName);
        var act = () => new XsltTransformEngine(stylesheet, XsltTransformer.CreateDefaultSchemaProvider());

        act.Should().Throw<XsltException>("an engine applies the typed-mode provisions before it runs on any entry point")
            .Which.Message.Should().Contain("XTSE3105");
    }
}
