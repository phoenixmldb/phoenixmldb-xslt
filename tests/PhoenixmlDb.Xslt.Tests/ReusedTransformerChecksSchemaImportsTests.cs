using PhoenixmlDb.XQuery;
using PhoenixmlDb.XQuery.Security;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A transformer that loads a second stylesheet under another resource policy, or a schema
/// provider kept across loads, holds a schema namespace only as the current policy allows it: the
/// policy's resolver is asked for one of the import's locations, as a first load would ask it. A
/// transformer's own provider is kept while the policy is the same object. All content is
/// supplied in memory.
/// </summary>
public sealed class ReusedTransformerChecksSchemaImportsTests(ITestOutputHelper output)
{
    private const string MainUri = "mem://app/main.xsl";
    private const string SchemaUri = "mem://app/s.xsd";
    private const string Xsl = "http://www.w3.org/1999/XSL/Transform";

    private const string Schema =
        "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" targetNamespace=\"urn:r20\"><xs:simpleType name=\"code\"><xs:restriction base=\"xs:string\"/></xs:simpleType></xs:schema>";

    private const string WithLocation =
        "<xsl:stylesheet version=\"3.0\" xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\"><xsl:import-schema namespace=\"urn:r20\" schema-location=\"s.xsd\"/><xsl:template name=\"xsl:initial-template\"><out/></xsl:template></xsl:stylesheet>";

    private const string NamespaceOnly =
        "<xsl:stylesheet version=\"3.0\" xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\"><xsl:import-schema namespace=\"urn:r20\"/><xsl:template name=\"xsl:initial-template\"><out/></xsl:template></xsl:stylesheet>";

    private sealed class Host(bool supplies) : ResourceResolverBase
    {
        public List<string> Asked { get; } = [];
        public override bool SuppliesAllContent => true;

        public override ResourceContent? ResolveContent(ResourceRequest request)
        {
            var absolute = request.BaseUri != null && Uri.TryCreate(request.BaseUri, request.Location, out var joined)
                ? joined.AbsoluteUri
                : request.Location;
            Asked.Add(absolute);
            return supplies && absolute == SchemaUri ? new ResourceContent(Schema, new Uri(absolute)) : null;
        }
    }

    private static ResourcePolicy PolicyOf(Host host) => ResourcePolicy.CreateBuilder().WithResourceResolver(host).Build();

    private async Task<string> Load(XsltTransformer t, string stylesheet, string step)
    {
        string outcome;
        try
        {
            await t.LoadStylesheetAsync(stylesheet, new Uri(MainUri));
            outcome = "loaded";
        }
#pragma warning disable CA1031 // the outcome of the load is the subject
        catch (Exception e)
#pragma warning restore CA1031
        {
            outcome = $"error {e.Message}";
        }
        output.WriteLine($"{step}: {outcome}");
        return outcome;
    }

    private void Print(string name, Host host) => output.WriteLine($"{name} asked: [{string.Join(", ", host.Asked)}]");

    private static void Expect(bool ok, string what, string actual)
    {
        // Assert.Fail prints the whole text; Assert.Equal would cut it.
        if (!ok) Assert.Fail($"expected: {what}\nactual: {actual}");
    }

    private static void ExpectAskedForTheSchema(string name, Host host) =>
        Expect(host.Asked.Count >= 1 && host.Asked.All(a => a == SchemaUri),
            $"{name} asked for {SchemaUri} (at least once, nothing else)", $"[{string.Join(", ", host.Asked)}]");

    [Fact]
    public async Task A_new_policy_object_gets_a_new_default_provider()
    {
        var h1 = new Host(supplies: true);
        var h2 = new Host(supplies: false);
        var t = new XsltTransformer { ResourcePolicy = PolicyOf(h1) };
        await Load(t, WithLocation, "load 1");
        var first = t.SchemaProvider;
        t.ResourcePolicy = PolicyOf(h2);
        var second = await Load(t, WithLocation, "load 2");
        Print("H1", h1);
        Print("H2", h2);
        output.WriteLine($"same provider: {ReferenceEquals(first, t.SchemaProvider)}");

        Expect(second.StartsWith("error XQST0059: xsl:import-schema failed", StringComparison.Ordinal),
            "load 2 fails with XQST0059: xsl:import-schema failed", second);
        ExpectAskedForTheSchema("H2", h2);
        // A new provider loads the schema, and its read gives this text. The check on a provider
        // that is kept gives the policy's own text without it (the next test).
        Expect(second.Contains("refused a schema document this schema refers to", StringComparison.Ordinal),
            "load 2 is a load on a new provider: the schema read's text", second);
    }

    [Fact]
    public async Task The_same_policy_object_keeps_the_default_provider()
    {
        var h1 = new Host(supplies: true);
        var t = new XsltTransformer { ResourcePolicy = PolicyOf(h1) };
        var first = await Load(t, WithLocation, "load 1");
        var provider = t.SchemaProvider;
        var askedAfterFirst = h1.Asked.ToList();
        var second = await Load(t, WithLocation, "load 2");
        Print("H1", h1);

        Expect(first == "loaded" && second == "loaded", "both loads succeed", $"{first} / {second}");
        Expect(ReferenceEquals(provider, t.SchemaProvider), "the same provider object", "another provider");
        Expect(h1.Asked.SequenceEqual(askedAfterFirst), "H1 not asked again by load 2",
            $"after load 1 [{string.Join(", ", askedAfterFirst)}], after load 2 [{string.Join(", ", h1.Asked)}]");
        ExpectAskedForTheSchema("H1", h1);
    }

    [Fact]
    public async Task A_kept_provider_asks_the_new_policy()
    {
        var h1 = new Host(supplies: true);
        var h3 = new Host(supplies: true);
        var provider = new XsdSchemaProvider();
        var t = new XsltTransformer { SchemaProvider = provider, ResourcePolicy = PolicyOf(h1) };
        var first = await Load(t, WithLocation, "load 1");
        t.ResourcePolicy = PolicyOf(h3);
        var second = await Load(t, WithLocation, "load 2");
        Print("H1", h1);
        Print("H3", h3);

        Expect(first == "loaded" && second == "loaded", "both loads succeed", $"{first} / {second}");
        Expect(ReferenceEquals(provider, t.SchemaProvider), "the provider the host set", "another provider");
        ExpectAskedForTheSchema("H3", h3);
    }

    [Fact]
    public async Task A_kept_provider_refuses_what_the_new_policy_does_not_supply()
    {
        var h1 = new Host(supplies: true);
        var h2 = new Host(supplies: false);
        var t = new XsltTransformer { SchemaProvider = new XsdSchemaProvider(), ResourcePolicy = PolicyOf(h1) };
        await Load(t, WithLocation, "load 1");
        t.ResourcePolicy = PolicyOf(h2);
        var second = await Load(t, WithLocation, "load 2");
        Print("H2", h2);

        Expect(second.StartsWith("error XQST0059: xsl:import-schema failed", StringComparison.Ordinal),
            "load 2 fails with XQST0059: xsl:import-schema failed", second);
        // The kept provider checks the location; it does not load the schema again (the test
        // before gives the text of a new provider's load).
        Expect(!second.Contains("refused a schema document this schema refers to", StringComparison.Ordinal),
            "load 2 is the check on the kept provider: not the schema read's text", second);
    }

    [Fact]
    public async Task A_namespace_only_import_under_a_new_policy_fails()
    {
        var h1 = new Host(supplies: true);
        var h3 = new Host(supplies: true);
        var t = new XsltTransformer { SchemaProvider = new XsdSchemaProvider(), ResourcePolicy = PolicyOf(h1) };
        await Load(t, WithLocation, "load 1");
        t.ResourcePolicy = PolicyOf(h3);
        var second = await Load(t, NamespaceOnly, "load 2");

        Expect(second.StartsWith("error XQST0059", StringComparison.Ordinal) && second.Contains("No schema location", StringComparison.Ordinal),
            "load 2 fails with XQST0059 ... No schema location", second);
    }

    [Fact]
    public async Task A_namespace_only_import_under_the_same_policy_is_kept()
    {
        var h1 = new Host(supplies: true);
        var t = new XsltTransformer { SchemaProvider = new XsdSchemaProvider(), ResourcePolicy = PolicyOf(h1) };
        var first = await Load(t, WithLocation, "load 1");
        var second = await Load(t, NamespaceOnly, "load 2");

        Expect(first == "loaded" && second == "loaded", "both loads succeed", $"{first} / {second}");
    }

    [Fact]
    public async Task A_failed_load_keeps_the_first_stylesheet_and_its_provider()
    {
        var h1 = new Host(supplies: true);
        var h2 = new Host(supplies: false);
        var t = new XsltTransformer { ResourcePolicy = PolicyOf(h1) };
        var first = await Load(t, WithLocation, "load 1");
        var provider = t.SchemaProvider;
        t.ResourcePolicy = PolicyOf(h2);
        await Load(t, WithLocation, "load 2");
        string result;
        try
        {
            t.SetInitialTemplate("initial-template", Xsl);
            result = "result " + (await t.TransformAsync((string?)null)).Trim();
        }
#pragma warning disable CA1031 // the outcome of the run is the subject
        catch (Exception e)
#pragma warning restore CA1031
        {
            result = $"error {e.Message}";
        }
        output.WriteLine(result);

        Expect(first == "loaded", "load 1 succeeds", first);
        Expect(result.StartsWith("result", StringComparison.Ordinal) && result.Contains("<out/>", StringComparison.Ordinal),
            "the run gives <out/>", result);
        Expect(ReferenceEquals(provider, t.SchemaProvider), "the provider of load 1", "another provider");
    }
}
