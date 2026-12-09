using PhoenixmlDb.XQuery;
using PhoenixmlDb.XQuery.Security;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A transformer made by <see cref="CompiledStylesheet.CreateTransformer"/> shares the schema
/// provider the compiled stylesheet made. A stylesheet loaded with that transformer starts a
/// provider of the transformer's own, as a new transformer has, and the shared one is not added
/// to: the other transformers of the compiled stylesheet keep the schemas they had. All content
/// is supplied in memory.
/// </summary>
public sealed class LoadOnACompiledStylesheetTransformerTests(ITestOutputHelper output)
{
    private const string MainUri = "mem://app/main.xsl";
    private const string SchemaUri = "mem://app/s.xsd";

    private const string Schema =
        "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" targetNamespace=\"urn:r20\"><xs:simpleType name=\"code\"><xs:restriction base=\"xs:string\"/></xs:simpleType></xs:schema>";

    private const string WithLocation =
        "<xsl:stylesheet version=\"3.0\" xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\"><xsl:import-schema namespace=\"urn:r20\" schema-location=\"s.xsd\"/><xsl:template name=\"xsl:initial-template\"><out/></xsl:template></xsl:stylesheet>";

    private const string NoSchema =
        "<xsl:stylesheet version=\"3.0\" xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\"><xsl:template name=\"xsl:initial-template\"><out/></xsl:template></xsl:stylesheet>";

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

    private static Task<CompiledStylesheet> Compile(Host host) =>
        CompiledStylesheet.CompileAsync(NoSchema, new Uri(MainUri), new XsltCompileOptions { ResourcePolicy = PolicyOf(host) });

    private static bool HasCode(ISchemaProvider? provider) => provider?.HasSchemaType("urn:r20", "code") == true;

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

    private static void Expect(bool ok, string what, string actual)
    {
        // Assert.Fail prints the whole text; Assert.Equal would cut it.
        if (!ok) Assert.Fail($"expected: {what}\nactual: {actual}");
    }

    [Fact]
    public async Task A_load_on_one_transformer_leaves_the_schemas_of_the_others_as_they_are()
    {
        var compiled = await Compile(new Host(supplies: true));
        var a = compiled.CreateTransformer();
        var loaded = await Load(a, WithLocation, "load on a");
        var b = compiled.CreateTransformer();

        Expect(loaded == "loaded", "the load on a succeeds", loaded);
        Expect(!HasCode(b.SchemaProvider) && !HasCode(compiled.SchemaProvider),
            "a load on another transformer does not change the schemas this one shares",
            $"b has urn:r20 code: {HasCode(b.SchemaProvider)}; the compiled stylesheet's provider has it: {HasCode(compiled.SchemaProvider)}");
    }

    [Fact]
    public async Task A_load_on_a_transformer_of_a_compiled_stylesheet_uses_a_provider_of_its_own()
    {
        var compiled = await Compile(new Host(supplies: true));
        var a = compiled.CreateTransformer();
        var loaded = await Load(a, WithLocation, "load on a");

        Expect(loaded == "loaded", "the load on a succeeds", loaded);
        Expect(!ReferenceEquals(a.SchemaProvider, compiled.SchemaProvider) && HasCode(a.SchemaProvider),
            "the load starts the transformer's own provider, as a new transformer has, and it holds the schema",
            $"same provider as the compiled stylesheet: {ReferenceEquals(a.SchemaProvider, compiled.SchemaProvider)}; a has urn:r20 code: {HasCode(a.SchemaProvider)}");
    }

    [Fact]
    public async Task A_later_load_under_another_policy_gets_a_new_provider()
    {
        var compiled = await Compile(new Host(supplies: true));
        var a = compiled.CreateTransformer();
        var first = await Load(a, WithLocation, "load 1");
        a.ResourcePolicy = PolicyOf(new Host(supplies: false));
        var second = await Load(a, WithLocation, "load 2");

        Expect(first == "loaded", "load 1 succeeds", first);
        Expect(second.StartsWith("error XQST0059: xsl:import-schema failed", StringComparison.Ordinal),
            "load 2 fails with XQST0059: xsl:import-schema failed", second);
        // A new provider loads the schema, and its read gives this text; a provider that was kept
        // gives the policy's own text without it.
        Expect(second.Contains("refused a schema document this schema refers to", StringComparison.Ordinal),
            "load 2 is a load on a new provider, as for a new transformer: the schema read's text", second);
        Expect(!HasCode(compiled.SchemaProvider), "the compiled stylesheet's provider is not added to",
            "the compiled stylesheet's provider has urn:r20 code");
    }

    [Fact]
    public async Task A_provider_the_host_set_is_kept()
    {
        var compiled = await Compile(new Host(supplies: true));
        var a = compiled.CreateTransformer();
        var own = new XsdSchemaProvider();
        a.SchemaProvider = own;
        var loaded = await Load(a, WithLocation, "load on a");

        Expect(loaded == "loaded", "the load on a succeeds", loaded);
        Expect(ReferenceEquals(a.SchemaProvider, own) && HasCode(own), "the provider the host set, holding the schema",
            $"same object: {ReferenceEquals(a.SchemaProvider, own)}; it has urn:r20 code: {HasCode(own)}");
        Expect(!HasCode(compiled.SchemaProvider), "the compiled stylesheet's provider is not added to",
            "the compiled stylesheet's provider has urn:r20 code");
    }

    [Fact]
    public async Task A_failed_load_keeps_the_shared_provider()
    {
        var compiled = await Compile(new Host(supplies: false));
        var a = compiled.CreateTransformer();
        var loaded = await Load(a, WithLocation, "load on a");

        Expect(loaded.StartsWith("error XQST0059: xsl:import-schema failed", StringComparison.Ordinal),
            "the load fails with XQST0059: xsl:import-schema failed", loaded);
        Expect(ReferenceEquals(a.SchemaProvider, compiled.SchemaProvider) && !HasCode(compiled.SchemaProvider),
            "a failed load changes nothing: the transformer keeps the shared provider, which is not added to",
            $"same provider: {ReferenceEquals(a.SchemaProvider, compiled.SchemaProvider)}; it has urn:r20 code: {HasCode(compiled.SchemaProvider)}");
    }
}
