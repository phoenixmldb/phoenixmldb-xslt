using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A node of another store that a function registered by a host returns enters the transformation
/// as a parameter does: its own copy in the transformation's store. It kept its store and its ids,
/// and fn:id, fn:key, fn:deep-equal, fn:in-scope-prefixes and the namespace context of xsl:evaluate
/// read those ids in the transformation's store, where they name other nodes. A parameter of the
/// same node, which is copied, gives the same results (the guard).
/// </summary>
/// <remarks>
/// The function is registered on the process-wide <see cref="PhoenixmlDb.XQuery.Functions.FunctionLibrary.Standard"/>
/// under a namespace of this class only; the library has no way to remove it again. The class runs on its own: a
/// registration while another test enumerates the library changes the collection under that enumeration.
/// </remarks>
[Collection(nameof(HostFunctionNodeSerial))]
public sealed class HostFunctionNodeTests
{
    private const string HostNs = "urn:test:osr4-host-function-node";
    private const string ForeignXml = "<a xmlns:q='urn:q'><b xml:id='k' v='1'/><c>t</c><q:x/></a>";
    private const string RunXml = "<x><b xml:id='k' v='9'/><c>u</c><d/></x>";

    private static readonly XdmDocument Foreign = new XQuery.XdmDocumentStore().LoadFromString(ForeignXml, "urn:test:osr4-foreign");

    static HostFunctionNodeTests()
    {
        PhoenixmlDb.XQuery.Functions.FunctionLibrary.Standard.Register(new ForeignDocument());
        PhoenixmlDb.XQuery.Functions.FunctionLibrary.Standard.Register(new SameNode());
    }

    /// <summary>h:same($n): returns its argument, a node the run already has.</summary>
    private sealed class SameNode : XQueryFunction
    {
        public override QName Name => new(StylesheetParser.ResolveNamespaceUri(HostNs), "same");

        public override XdmSequenceType ReturnType => new() { ItemType = ItemType.Node, Occurrence = Occurrence.ExactlyOne };

        public override IReadOnlyList<FunctionParameterDef> Parameters =>
        [
            new() { Name = new QName(NamespaceId.None, "n"), Type = new XdmSequenceType { ItemType = ItemType.Node, Occurrence = Occurrence.ExactlyOne } },
        ];

        public override ValueTask<object?> InvokeAsync(IReadOnlyList<object?> arguments, PhoenixmlDb.XQuery.Ast.ExecutionContext context)
            => ValueTask.FromResult(arguments[0] is object?[] { Length: 1 } one ? one[0] : arguments[0]);
    }

    private sealed class ForeignDocument : XQueryFunction
    {
        public override QName Name => new(StylesheetParser.ResolveNamespaceUri(HostNs), "doc");

        public override XdmSequenceType ReturnType => new() { ItemType = ItemType.Document, Occurrence = Occurrence.ExactlyOne };

        public override IReadOnlyList<FunctionParameterDef> Parameters => [];

        public override ValueTask<object?> InvokeAsync(IReadOnlyList<object?> arguments, PhoenixmlDb.XQuery.Ast.ExecutionContext context)
            => ValueTask.FromResult<object?>(Foreign);
    }

    private static async Task<string> RunAsync(string select, bool viaParameter)
    {
        var source = viaParameter ? "$p" : "h:doc()";
        var transformer = new XsltTransformer();
        await transformer.LoadStylesheetAsync($"""
            <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:h="{HostNs}"
                xmlns:xs="http://www.w3.org/2001/XMLSchema" exclude-result-prefixes="h xs">
              <xsl:output method="text"/>
              <xsl:param name="p"/>
              <xsl:key name="kv" match="b" use="@v"/>
              <xsl:template match="/">
                <xsl:variable name="d" select="{source}"/>
                <xsl:value-of select="{select}"/>
              </xsl:template>
            </xsl:stylesheet>
            """);
        if (viaParameter)
            transformer.SetParameter("p", Foreign);
        return (await transformer.TransformAsync(RunXml)).Trim();
    }

    [Theory]
    [InlineData("string(id('k', $d)/@v)", "1")]
    [InlineData("string(element-with-id('k', $d)/@v)", "1")]
    [InlineData("count(key('kv', '1', $d))", "1")]
    [InlineData("deep-equal($d/*, parse-xml(&quot;&lt;a xmlns:q='urn:q'>&lt;b xml:id='k' v='1'/>&lt;c>t&lt;/c>&lt;q:x/>&lt;/a>&quot;)/*)", "true")]
    [InlineData("string-join(sort(in-scope-prefixes($d/*/*[1])), ' ')", "q xml")]
    [InlineData("count($d/a/c) = 1 and string($d/a/c) = 't'", "true")]
    public async Task A_node_a_host_function_returns_is_read_in_its_own_tree(string select, string expected)
    {
        (await RunAsync(select, viaParameter: true)).Should().Be(expected, "a parameter of the node is copied in");
        (await RunAsync(select, viaParameter: false)).Should().Be(expected);
    }

    /// <summary>A node of the run that a host function returns is the same node: no copy.</summary>
    [Theory]
    [InlineData("h:same(/x/b) is /x/b", "true")]
    [InlineData("generate-id(h:same(/x/b)) = generate-id(/x/b)", "true")]
    [InlineData("h:same(/x/b) &lt;&lt; /x/c and h:same(/x/d) >> h:same(/x/c)", "true")]
    [InlineData("string(h:same(/x/b)/@v)", "9")]
    public async Task A_node_of_the_run_that_a_host_function_returns_keeps_its_identity(string select, string expected)
        => (await RunAsync(select, viaParameter: false)).Should().Be(expected);

    [Fact]
    public async Task The_namespace_context_of_xsl_evaluate_is_read_in_the_nodes_own_tree()
    {
        async Task<string> Evaluate(string context, bool viaParameter)
        {
            var transformer = new XsltTransformer();
            await transformer.LoadStylesheetAsync($$"""
                <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform" xmlns:h="{{HostNs}}"
                    exclude-result-prefixes="h">
                  <xsl:output method="text"/>
                  <xsl:param name="p"/>
                  <xsl:template match="/">
                    <xsl:variable name="d" select="{{context}}"/>
                    <xsl:evaluate xpath="'count(.//q:x)'" context-item="$d" namespace-context="$d/*"/>
                  </xsl:template>
                </xsl:stylesheet>
                """);
            if (viaParameter)
                transformer.SetParameter("p", Foreign);
            return (await transformer.TransformAsync(RunXml)).Trim();
        }

        (await Evaluate("$p", viaParameter: true)).Should().Be("1");
        (await Evaluate("h:doc()", viaParameter: false)).Should().Be("1");
    }
}

[CollectionDefinition(nameof(HostFunctionNodeSerial), DisableParallelization = true)]
public sealed class HostFunctionNodeSerial;
