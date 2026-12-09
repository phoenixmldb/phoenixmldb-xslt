using PhoenixmlDb.XQuery.Security;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// The check that an overriding variable or parameter declares the same type as the one it
/// overrides reads the schemas of a union type as the resource policy lets the compile read them:
/// the host's content first, then a file the policy allows. A location that is not read leaves
/// the member types unknown, and the XTSE3070 message says which location and why.
/// </summary>
public sealed class PolicyReadsOverrideSchemaTests : IDisposable
{
    private const string MemMain = "mem://app/main.xsl";

    private const string Head = "version=\"3.0\" xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\" xmlns:xs=\"http://www.w3.org/2001/XMLSchema\" exclude-result-prefixes=\"#all\" expand-text=\"yes\"";

    private const string U2 =
        "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:simpleType name=\"u2\"><xs:union memberTypes=\"xs:time xs:dateTime xs:date\"/></xs:simpleType></xs:schema>";

    private const string U2X =
        "<xs:schema xmlns:xs=\"http://www.w3.org/2001/XMLSchema\"><xs:simpleType name=\"u2\"><xs:union memberTypes=\"xs:dateTime xs:date\"/></xs:simpleType></xs:schema>";

    private const string LibV =
        "<xsl:package name=\"urn:lib\" package-version=\"1.0\" " + Head + "><xsl:import-schema><xs:schema><xs:simpleType name=\"u1\"><xs:union memberTypes=\"xs:date xs:time xs:dateTime\"/></xs:simpleType></xs:schema></xsl:import-schema><xsl:variable name=\"var\" as=\"u1\" select=\"current-dateTime()\" visibility=\"public\"/></xsl:package>";

    private const string MainV =
        "<xsl:package name=\"urn:main\" package-version=\"1.0\" " + Head + "><xsl:import-schema schema-location=\"u2.xsd\"/><xsl:use-package name=\"urn:lib\" package-version=\"1.0\"><xsl:override><xsl:variable name=\"var\" as=\"u2\" select=\"current-date()\" visibility=\"public\"/></xsl:override></xsl:use-package><xsl:template name=\"main\" visibility=\"public\"><out>{$var instance of xs:date}</out></xsl:template></xsl:package>";

    private const string LibP =
        "<xsl:package name=\"urn:lib\" package-version=\"1.0\" " + Head + "><xsl:import-schema><xs:schema><xs:simpleType name=\"u1\"><xs:union memberTypes=\"xs:date xs:time xs:dateTime\"/></xs:simpleType></xs:schema></xsl:import-schema><xsl:param name=\"var\" as=\"u1\" select=\"current-dateTime()\"/></xsl:package>";

    private const string MainP =
        "<xsl:package name=\"urn:main\" package-version=\"1.0\" " + Head + "><xsl:import-schema schema-location=\"u2.xsd\"/><xsl:use-package name=\"urn:lib\" package-version=\"1.0\"><xsl:override><xsl:param name=\"var\" as=\"u2\" select=\"current-date()\"/></xsl:override></xsl:use-package><xsl:template name=\"main\" visibility=\"public\"><out>{$var instance of xs:date}</out></xsl:template></xsl:package>";

    private readonly ITestOutputHelper _output;
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "phx-ovpolicy-" + Guid.NewGuid().ToString("N"));

    public PolicyReadsOverrideSchemaTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
    }

    private enum Supply { Same, Other, Nothing, Fails }

    private sealed class Host(Supply supply) : ResourceResolverBase
    {
        public List<(string Name, string Module, ResourceAccessKind Access)> Asked { get; } = [];
        public override bool SuppliesAllContent => true;

        public override ResourceContent? ResolveContent(ResourceRequest request)
        {
            var absolute = request.BaseUri != null && Uri.TryCreate(request.BaseUri, request.Location, out var joined)
                ? joined.AbsoluteUri
                : request.Location;
            var name = absolute[(absolute.LastIndexOf('/') + 1)..];
            Asked.Add((name, request.ModuleUri?.AbsoluteUri ?? "(none)", request.Access));
            if (name != "u2.xsd")
                return null;
            return supply switch
            {
                Supply.Same => new ResourceContent(U2, new Uri(absolute)),
                Supply.Other => new ResourceContent(U2X, new Uri(absolute)),
                Supply.Fails => throw new IOException("host failed"),
                _ => null,
            };
        }
    }

    private static ResourcePolicy PolicyOf(Host host) => ResourcePolicy.CreateBuilder().WithResourceResolver(host).Build();

    private string FileMain => Path.Combine(_dir, "main.xsl");

    private async Task<string> RunAsync(string library, string principal, string baseUri, ResourcePolicy? policy, Host? host = null)
    {
        var libPath = Path.Combine(_dir, "lib.xsl");
        await File.WriteAllTextAsync(libPath, library, TestContext.Current.CancellationToken);
        var catalog = new Dictionary<string, List<(string? Version, string FilePath)>> { ["urn:lib"] = new() { ("1.0", libPath) } };
        string outcome;
        try
        {
            var t = new XsltTransformer { ResourcePolicy = policy };
            await t.LoadStylesheetAsync(principal, new Uri(baseUri), null, catalog);
            t.SetInitialTemplate("main");
            outcome = "result " + (await t.TransformAsync("<in/>")).Trim();
        }
#pragma warning disable CA1031 // the outcome of the compile is the subject
        catch (Exception e)
#pragma warning restore CA1031
        {
            outcome = $"error {e.GetType().Name}: {e.Message}";
        }
        _output.WriteLine(outcome);
        if (host is not null)
            foreach (var (name, module, access) in host.Asked)
                _output.WriteLine($"name={name} module={module} access={access}");
        return outcome;
    }

    private void WriteU2() => File.WriteAllText(Path.Combine(_dir, "u2.xsd"), U2);

    private static void Expect(bool ok, string what, string actual)
    {
        // Assert.Fail prints the whole text; Assert.Equal would cut it.
        if (!ok) Assert.Fail($"expected: {what}\nactual: {actual}");
    }

    private static void ExpectXtse3070(string outcome, string? reason) =>
        Expect(outcome.StartsWith("error XsltException: XTSE3070", StringComparison.Ordinal)
               && (reason is null || outcome.Contains(reason, StringComparison.Ordinal)),
            reason is null ? "error XsltException: XTSE3070" : $"error XsltException: XTSE3070 containing \"{reason}\"", outcome);

    [Fact]
    public async Task A_host_supplied_schema_decides_the_override_type()
    {
        var host = new Host(Supply.Same);
        var outcome = await RunAsync(LibV, MainV, MemMain, PolicyOf(host), host);
        Expect(outcome == "result <out>true</out>", "result <out>true</out>", outcome);
        var u2 = host.Asked.Where(a => a.Name == "u2.xsd").ToList();
        Expect(u2.Count >= 1 && u2.All(a => a.Module == MemMain && a.Access == ResourceAccessKind.ImportStylesheet),
            $"u2.xsd asked with module={MemMain} access=ImportStylesheet",
            string.Join(", ", u2.Select(a => $"module={a.Module} access={a.Access}")));
    }

    [Fact]
    public async Task A_host_supplied_schema_with_other_members_is_XTSE3070()
    {
        var host = new Host(Supply.Other);
        var outcome = await RunAsync(LibV, MainV, MemMain, PolicyOf(host), host);
        ExpectXtse3070(outcome, null);
        Expect(!outcome.Contains("are not known", StringComparison.Ordinal), "no \"are not known\" clause", outcome);
    }

    [Fact]
    public async Task A_schema_file_the_host_does_not_supply_is_not_read()
    {
        WriteU2();
        var host = new Host(Supply.Nothing);
        var outcome = await RunAsync(LibV, MainV, FileMain, PolicyOf(host), host);
        ExpectXtse3070(outcome, "was refused:");
        ExpectXtse3070(outcome, "did not supply it");
    }

    [Fact]
    public async Task Without_a_policy_the_schema_file_is_read_as_before()
    {
        WriteU2();
        var outcome = await RunAsync(LibV, MainV, FileMain, null);
        Expect(outcome == "result <out>true</out>", "result <out>true</out>", outcome);
    }

    [Fact]
    public async Task A_host_supplied_schema_decides_a_parameter_override()
    {
        var host = new Host(Supply.Same);
        var outcome = await RunAsync(LibP, MainP, MemMain, PolicyOf(host), host);
        Expect(outcome == "result <out>true</out>", "result <out>true</out>", outcome);
    }

    [Fact]
    public async Task A_host_failure_in_the_override_check_names_the_host_error()
    {
        var host = new Host(Supply.Fails);
        ExpectXtse3070(await RunAsync(LibV, MainV, MemMain, PolicyOf(host), host), "host error IOException: host failed");
    }

    [Fact]
    public async Task A_schema_file_the_policy_refuses_is_not_read()
    {
        WriteU2();
        ExpectXtse3070(await RunAsync(LibV, MainV, FileMain, ResourcePolicy.CreateBuilder().Build()), "refused by the resource policy");
    }

    [Fact]
    public async Task A_missing_schema_file_is_unknown_as_before() =>
        ExpectXtse3070(await RunAsync(LibV, MainV, FileMain, ResourcePolicy.CreateBuilder().Build()), null);
}
