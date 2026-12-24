using System.Globalization;
using BenchmarkDotNet.Attributes;

namespace PhoenixmlDb.Xslt.Bench;

/// <summary>
/// Benchmarks whose counts vary, so that the growth of the time and the allocated bytes shows
/// (part of xslt#674). The stylesheet is compiled once in the setup, and the setup checks the
/// output of one transformation. The benchmark is one transformation: it parses the input,
/// applies the stylesheet and returns the text.
/// </summary>
/// <remarks>Run with <c>scaling</c>, or check the outputs only with <c>scaling-check</c> (see Program.cs).</remarks>
public abstract class ScalingBenchmark
{
    private XsltTransformer _transformer = null!;
    private string _input = null!;

    protected static string Items(int count)
        => string.Concat(Enumerable.Range(1, count).Select(i => $"<item n=\"{i}\"/>"));

    protected void Prepare(string declarations, string input, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        _transformer = new XsltTransformer();
        _transformer.LoadStylesheetAsync($"""
            <xsl:stylesheet version="3.0" xmlns:xsl="http://www.w3.org/1999/XSL/Transform">
              <xsl:output method="text"/>
              {declarations}
            </xsl:stylesheet>
            """).GetAwaiter().GetResult();
        _input = input;
        // Also the one transformation outside the measurement, for the first-use cost.
        var output = _transformer.TransformAsync(_input).GetAwaiter().GetResult();
        if (output != expected)
            throw new InvalidOperationException(
                $"{GetType().Name}: the output ({output.Length} characters) is not the expected one ({expected.Length} characters).");
    }

    [Benchmark]
    public Task<string> Apply() => _transformer.TransformAsync(_input);
}

/// <summary>key() called many times, for keys that each select one node.</summary>
public class KeyLookupBenchmark : ScalingBenchmark
{
    [Params(100, 1000)]
    public int Nodes { get; set; }

    [Params(100, 1000)]
    public int Lookups { get; set; }

    [GlobalSetup]
    public void Setup() => Prepare($$"""
        <xsl:key name="item" match="item" use="@n"/>
        <xsl:template match="/">
          <xsl:value-of select="sum(for $i in 1 to {{Lookups}} return count(key('item', string(($i - 1) mod {{Nodes}} + 1))))"/>
        </xsl:template>
        """, $"<data>{Items(Nodes)}</data>", Lookups.ToString(CultureInfo.InvariantCulture));
}

/// <summary>id() called many times against a document whose IDs all resolve.</summary>
public class IdLookupBenchmark : ScalingBenchmark
{
    [Params(100, 1000)]
    public int Nodes { get; set; }

    [Params(100, 1000)]
    public int Lookups { get; set; }

    [GlobalSetup]
    public void Setup() => Prepare($$"""
        <xsl:template match="/">
          <xsl:value-of select="sum(for $i in 1 to {{Lookups}} return count(id('id' || string(($i - 1) mod {{Nodes}} + 1))))"/>
        </xsl:template>
        """, $"<data>{IdItems(Nodes)}</data>", Lookups.ToString(CultureInfo.InvariantCulture));

    private static string IdItems(int count)
        => string.Concat(Enumerable.Range(1, count).Select(i => $"<item xml:id=\"id{i}\"/>"));
}

/// <summary>Match patterns with a position: among siblings, descendants, and all selected nodes.</summary>
public class PositionalPatternBenchmark : ScalingBenchmark
{
    private const int Groups = 10;

    [Params("group/item[1]", "group/descendant::item[1]", "(data/descendant::item)[1]")]
    public string Pattern { get; set; } = "group/item[1]";

    [Params(10, 40)]
    public int ItemsPerGroup { get; set; }

    [GlobalSetup]
    public void Setup() => Prepare($$"""
        <xsl:template match="/"><xsl:apply-templates select="data/group/item"/></xsl:template>
        <xsl:template match="{{Pattern}}" priority="1">1</xsl:template>
        <xsl:template match="item" priority="0"/>
        """,
        $"<data>{string.Concat(Enumerable.Repeat($"<group>{Items(ItemsPerGroup)}</group>", Groups))}</data>",
        new string('1', Pattern.StartsWith('(') ? 1 : Groups));
}

/// <summary>Template lookup: one rule for each element name, and items of each name in turn.</summary>
public class TemplateLookupBenchmark : ScalingBenchmark
{
    [Params(10, 100)]
    public int Rules { get; set; }

    [Params(100, 1000)]
    public int Nodes { get; set; }

    [GlobalSetup]
    public void Setup() => Prepare(
        "<xsl:template match=\"/\"><xsl:apply-templates select=\"data/*\"/></xsl:template>"
            + string.Concat(Enumerable.Range(0, Rules).Select(i => $"<xsl:template match=\"e{i}\">x</xsl:template>")),
        $"<data>{string.Concat(Enumerable.Range(0, Nodes).Select(i => $"<e{i % Rules}/>"))}</data>",
        new string('x', Nodes));
}

/// <summary>Many small bodies of a variable with an element type.</summary>
public class TypedBodyBenchmark : ScalingBenchmark
{
    [Params(100, 1000)]
    public int Bodies { get; set; }

    [GlobalSetup]
    public void Setup() => Prepare("""
        <xsl:template match="/">
          <xsl:for-each select="data/item">
            <xsl:variable name="entry" as="element(entry)"><entry n="{@n}"/></xsl:variable>
            <xsl:value-of select="$entry/@n"/>
          </xsl:for-each>
        </xsl:template>
        """, $"<data>{Items(Bodies)}</data>",
        string.Concat(Enumerable.Range(1, Bodies).Select(i => i.ToString(CultureInfo.InvariantCulture))));
}

/// <summary>The scaling benchmark classes, and a check of each case without BenchmarkDotNet.</summary>
public static class ScalingBenchmarks
{
    internal static readonly Type[] Types =
        [typeof(KeyLookupBenchmark), typeof(IdLookupBenchmark), typeof(PositionalPatternBenchmark), typeof(TemplateLookupBenchmark), typeof(TypedBodyBenchmark)];

    public static void Check()
    {
        var cases = 0;
        foreach (var nodes in new[] { 100, 1000 })
        {
            foreach (var lookups in new[] { 100, 1000 })
            {
                Run(new KeyLookupBenchmark { Nodes = nodes, Lookups = lookups }.Setup);
                Run(new IdLookupBenchmark { Nodes = nodes, Lookups = lookups }.Setup);
            }
            foreach (var rules in new[] { 10, 100 })
                Run(new TemplateLookupBenchmark { Rules = rules, Nodes = nodes }.Setup);
            Run(new TypedBodyBenchmark { Bodies = nodes }.Setup);
        }
        foreach (var pattern in new[] { "group/item[1]", "group/descendant::item[1]", "(data/descendant::item)[1]" })
        {
            foreach (var items in new[] { 10, 40 })
                Run(new PositionalPatternBenchmark { Pattern = pattern, ItemsPerGroup = items }.Setup);
        }
        Console.WriteLine($"scaling-check: {cases} cases have the expected output");

        void Run(Action setup)
        {
            setup();
            cases++;
        }
    }
}
