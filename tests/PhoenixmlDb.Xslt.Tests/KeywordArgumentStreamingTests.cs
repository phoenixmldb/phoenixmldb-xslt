using AwesomeAssertions;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Parser;
using PhoenixmlDb.XQuery.Security;
using PhoenixmlDb.Xslt.Ast;
using PhoenixmlDb.Xslt.Engine;
using PhoenixmlDb.Xslt.Engine.Streamability;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// Calls written with keyword arguments (<c>name := value</c>) in a stylesheet. The planner puts
/// the arguments in parameter order for the plan only: the call stays as written, because the
/// expressions of a compiled stylesheet are shared by its transformations. A template or
/// xsl:source-document body that holds such a call runs on a buffered copy of its input.
/// </summary>
public sealed class KeywordArgumentStreamingTests
{
    private const string Input = "<root><item><x>1</x><x>2</x></item><item><x>3</x></item></root>";

    private const string Head =
        """<xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" exclude-result-prefixes="#all"><xsl:output method="xml" omit-xml-declaration="yes"/><xsl:mode streamable="yes" on-no-match="shallow-copy"/>""";

    private static string Sheet(string rules) => Head + rules + "</xsl:stylesheet>";

    private static async Task<string> RunAsync(CompiledStylesheet compiled, bool tree)
    {
        var t = compiled.CreateTransformer();
        t.StreamingFallback = true;
        t.DisableStreaming = tree;
        return await t.TransformAsync(Input);
    }

    private static FunctionCallExpression ValueOfCall(XsltTemplate template)
        => (FunctionCallExpression)template.Body.Instructions.OfType<XsltValueOf>().Single().Select!;

    /// <summary>The terms of the buffer choice for a template rule that read only the body.</summary>
    private static (bool Plan, bool Detector, bool Several, bool Absorbing, bool Proven) BufferTerms(CompiledStylesheet compiled)
    {
        var stylesheet = compiled.Stylesheet;
        var body = stylesheet.Templates[0].Body;
        var plan = StreamingPlanner.Plan(body, new StreamingContext(Posture.Striding, InStreamedScope: true));
        return (
            plan is StreamingPlan.BufferMatchedSubtree or StreamingPlan.BufferWholeInput,
            StreamingSubtreeBufferDetector.RequiresSubtreeBuffer(body),
            StreamabilityChecker.HasSeveralConsumingOperands(body),
            StreamingSubtreeBufferDetector.RequiresSubtreeBufferForAbsorbingFunctions(body, stylesheet.Functions),
            StreamedBodyShape.IsProvenForElement(body, stylesheet));
    }

    [Fact]
    public async Task The_buffer_choice_for_a_keyword_call_is_the_same_before_and_after_a_tree_transformation()
    {
        var compiled = await CompiledStylesheet.CompileAsync(Sheet(
            """<xsl:template match="item"><xsl:sequence select="copy-of(input := .)"/></xsl:template>"""),
            cancellationToken: TestContext.Current.CancellationToken);

        var call = (FunctionCallExpression)compiled.Stylesheet.Templates[0].Body.Instructions.OfType<XsltSequence>().Single().Select!;
        var arguments = call.Arguments;
        var before = BufferTerms(compiled);
        await RunAsync(compiled, tree: true);
        var after = BufferTerms(compiled);

        call.Arguments.Should().BeSameAs(arguments, "evaluating the call leaves it as written");
        after.Should().Be(before, "evaluating the call leaves it as written");
        (before.Plan || before.Detector || before.Several || before.Absorbing || !before.Proven)
            .Should().BeTrue("a body that copies the matched element runs on a buffered copy");
    }

    [Fact]
    public async Task A_transformation_leaves_a_keyword_call_as_written()
    {
        // A value the logical rewriter does not change, so the call is the stylesheet's own.
        var compiled = await CompiledStylesheet.CompileAsync(Sheet(
            """<xsl:template match="/"><xsl:value-of select="abs(arg := 2)"/></xsl:template>"""),
            cancellationToken: TestContext.Current.CancellationToken);
        var call = ValueOfCall(compiled.Stylesheet.Templates[0]);
        var arguments = call.Arguments;

        (await RunAsync(compiled, tree: true)).Should().Be("2");

        call.Arguments.Should().BeSameAs(arguments, "the expressions are shared by the transformations");
        call.Arguments.Should().ContainSingle().Which.Should().BeOfType<KeywordArgument>();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Copy_of_with_a_keyword_argument_gives_the_positional_result(bool tree)
    {
        var keyword = await CompiledStylesheet.CompileAsync(Sheet(
            """<xsl:template match="item"><xsl:sequence select="copy-of(input := .)"/></xsl:template>"""),
            cancellationToken: TestContext.Current.CancellationToken);
        var positional = await CompiledStylesheet.CompileAsync(Sheet(
            """<xsl:template match="item"><xsl:sequence select="copy-of(.)"/></xsl:template>"""),
            cancellationToken: TestContext.Current.CancellationToken);

        (await RunAsync(keyword, tree)).Should().Be(await RunAsync(positional, tree: true));
    }

    [Fact]
    public async Task An_unknown_keyword_gives_the_same_error_on_each_transformation()
    {
        var compiled = await CompiledStylesheet.CompileAsync(Sheet(
            """<xsl:template match="/"><xsl:value-of select="abs(nosuch := -2)"/></xsl:template>"""),
            cancellationToken: TestContext.Current.CancellationToken);

        var first = await FluentActions.Awaiting(() => RunAsync(compiled, tree: true)).Should().ThrowAsync<Exception>();
        var second = await FluentActions.Awaiting(() => RunAsync(compiled, tree: true)).Should().ThrowAsync<Exception>();

        first.Which.Message.Should().Contain("nosuch");
        second.Which.Message.Should().Be(first.Which.Message);
    }

    private sealed class MemoryResolver : ResourceResolverBase
    {
        public Dictionary<string, string> Content { get; } = new(StringComparer.Ordinal);
        public override bool SuppliesAllContent => true;

        public override ResourceContent? ResolveContent(ResourceRequest request)
        {
            var absolute = request.BaseUri != null && Uri.TryCreate(request.BaseUri, request.Location, out var joined)
                ? joined.AbsoluteUri
                : request.Location;
            return Content.TryGetValue(absolute, out var text) ? new ResourceContent(text, new Uri(absolute)) : null;
        }
    }

    private static readonly Uri SheetBase = new("mem://app/main.xsl");

    private static async Task<string> SourceDocumentAsync(CompiledStylesheet compiled, bool tree)
    {
        var host = new MemoryResolver();
        host.Content["mem://app/in.xml"] = "<r><a>x_y</a><a>z</a></r>";
        var t = compiled.CreateTransformer();
        t.ResourcePolicy = ResourcePolicy.CreateBuilder().WithResourceResolver(host).Build();
        t.StreamingFallback = true;
        t.DisableStreaming = tree;
        t.SetInitialTemplate("main");
        return await t.TransformAsync((string?)null);
    }

    private static Task<CompiledStylesheet> SourceDocumentSheetAsync(string select)
        => CompiledStylesheet.CompileAsync(Sheet(
            $"""<xsl:template name="main"><xsl:source-document streamable="yes" href="in.xml"><xsl:value-of select="{select}"/></xsl:source-document></xsl:template>"""),
            SheetBase, cancellationToken: TestContext.Current.CancellationToken);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_source_document_body_with_a_keyword_call_gives_the_positional_result_on_each_transformation(bool treeFirst)
    {
        var keyword = await SourceDocumentSheetAsync("translate(arg := head(/r/a), mapString := '_', transString := ' ')");
        var positional = await SourceDocumentSheetAsync("translate(head(/r/a), '_', ' ')");
        var expected = await SourceDocumentAsync(positional, tree: true);

        var first = await SourceDocumentAsync(keyword, tree: treeFirst);
        var second = await SourceDocumentAsync(keyword, tree: !treeFirst);

        expected.Should().Be("x y");
        first.Should().Be(expected);
        second.Should().Be(expected);
    }

    /// <summary>
    /// Bodies that run on the live reader when written positionally, each with the same call written
    /// with keyword arguments. The site is the rule: <c>item</c> (an element) or <c>/</c> (the document node).
    /// </summary>
    public static TheoryData<string, string, string> Bodies() => new()
    {
        // A predicate of a step from a variable.
        {
            "item",
            """<xsl:value-of select="count($g/r/a[@k = substring(sourceString := '1', start := 1)])"/>""",
            """<xsl:value-of select="count($g/r/a[@k = substring('1', 1)])"/>"""
        },
        // The per-item part of an aggregate over the input.
        {
            "/",
            """<xsl:value-of select="sum(r/x ! number(arg := .))"/>""",
            """<xsl:value-of select="sum(r/x ! number(.))"/>"""
        },
        // A parameter passed to the next iteration.
        {
            "item",
            """<xsl:iterate select="child::x"><xsl:param name="n" select="0"/><xsl:next-iteration><xsl:with-param name="n" select="$n + abs(arg := 1)"/></xsl:next-iteration></xsl:iterate>""",
            """<xsl:iterate select="child::x"><xsl:param name="n" select="0"/><xsl:next-iteration><xsl:with-param name="n" select="$n + abs(1)"/></xsl:next-iteration></xsl:iterate>"""
        },
        // The separator of xsl:value-of.
        {
            "item",
            """<xsl:value-of select="'a', 'b'" separator="{substring(sourceString := ',', start := 1)}"/>""",
            """<xsl:value-of select="'a', 'b'" separator="{substring(',', 1)}"/>"""
        },
    };

    private static bool RunsOnTheLiveReader(string site, string body)
    {
        var stylesheet = new StylesheetParser(new XQueryExpressionParser()).Parse(
            Head + $"""<xsl:param name="g" as="document-node()?" select="()"/><xsl:template match="{site}">"""
            + body + "</xsl:template></xsl:stylesheet>");
        var rule = stylesheet.Templates[0].Body;
        return site == "/"
            ? StreamedBodyShape.IsProvenForDocument(rule, stylesheet)
            : StreamedBodyShape.IsProvenForElement(rule, stylesheet);
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void The_positional_body_runs_on_the_live_reader(string site, string keywordBody, string positionalBody)
    {
        _ = keywordBody;
        RunsOnTheLiveReader(site, positionalBody).Should().BeTrue("the control shows the body is one the live reader runs");
    }

    [Theory]
    [MemberData(nameof(Bodies))]
    public void A_body_with_a_keyword_call_runs_on_a_buffered_copy(string site, string keywordBody, string positionalBody)
    {
        _ = positionalBody;
        RunsOnTheLiveReader(site, keywordBody).Should().BeFalse("a body with a keyword call runs on a buffered copy");
    }
}
