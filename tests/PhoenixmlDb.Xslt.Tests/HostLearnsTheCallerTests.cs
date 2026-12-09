using PhoenixmlDb.XQuery.Security;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A host's resolver is told who asks (<see cref="ResourceRequest.ModuleUri"/>) for an
/// xsl:source-document and for an external entity in a stylesheet module: the module that runs the
/// instruction or whose text names the entity. The module cannot change it; the base URI is the static
/// base in force. All content is supplied in memory.
/// </summary>
public sealed class HostLearnsTheCallerTests(ITestOutputHelper output)
{
    private const string MainUri = "mem://app/main.xsl";
    private const string Xsl = "http://www.w3.org/1999/XSL/Transform";

    private sealed class Recorder(IReadOnlyDictionary<string, string> content) : ResourceResolverBase
    {
        public List<string> Requests { get; } = [];

        public override ResourceContent? ResolveContent(ResourceRequest request)
        {
            var absolute = request.BaseUri != null && Uri.TryCreate(request.BaseUri, request.Location, out var joined)
                ? joined.AbsoluteUri
                : request.Location;
            // Keyed by the last name of the location, which may be written relative or absolute.
            Requests.Add($"name={absolute[(absolute.LastIndexOf('/') + 1)..]} base={request.BaseUri?.AbsoluteUri} module={request.ModuleUri?.AbsoluteUri} access={request.Access}");
            foreach (var (tail, text) in content)
                if (absolute.EndsWith(tail, StringComparison.Ordinal))
                    return new ResourceContent(text, new Uri(absolute));
            return null;
        }
    }

    private async Task<Recorder> Run(string stylesheet, Dictionary<string, string> content, bool dtd = false)
    {
        var host = new Recorder(content);
        var builder = ResourcePolicy.CreateBuilder().WithResourceResolver(host);
        var t = new XsltTransformer { ResourcePolicy = (dtd ? builder.AllowDtdProcessing() : builder).Build(), AllowDtdProcessing = dtd };
        string result;
        try
        {
            await t.LoadStylesheetAsync(stylesheet, new Uri(MainUri));
            t.SetInitialTemplate("initial-template", Xsl);
            result = "result " + (await t.TransformAsync((string?)null)).Trim();
        }
#pragma warning disable CA1031 // what the host was asked is the subject
        catch (Exception e)
#pragma warning restore CA1031
        {
            result = $"error {e.GetType().Name}: {e.Message}";
        }
        output.WriteLine(result);
        foreach (var r in host.Requests)
            output.WriteLine("request " + r);
        return host;
    }

    private static void Check(string expectedEnd, IReadOnlyList<string> requests)
    {
        // Assert.Fail prints the whole text; Assert.Equal would cut it.
        if (!requests.Any(r => r.EndsWith(expectedEnd, StringComparison.Ordinal)))
            Assert.Fail("expected: " + expectedEnd + "\nactual: " + string.Join("\n", requests));
    }

    private static string Module(string template) =>
        $"<xsl:stylesheet version=\"3.0\" xmlns:xsl=\"{Xsl}\"><xsl:template name=\"xsl:initial-template\">{template}</xsl:template></xsl:stylesheet>";

    private const string Import = "<xsl:stylesheet version=\"3.0\" xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\"><xsl:import href=\"lib/m.xsl\"/></xsl:stylesheet>";

    private const string SourceDocument = "<xsl:source-document href=\"s.xml\"><xsl:value-of select=\".\"/></xsl:source-document>";

    [Fact]
    public async Task A_source_document_request_names_the_stylesheet()
        => Check("name=s.xml base=mem://app/main.xsl module=mem://app/main.xsl access=ReadDocument",
            (await Run(Module(SourceDocument), new() { ["s.xml"] = "<s>ok</s>" })).Requests);

    [Fact]
    public async Task A_source_document_request_names_the_imported_module()
        => Check("name=s.xml base=mem://app/lib/m.xsl module=mem://app/lib/m.xsl access=ReadDocument",
            (await Run(Import, new() { ["lib/m.xsl"] = Module(SourceDocument), ["s.xml"] = "<s>ok</s>" })).Requests);

    [Fact]
    public async Task The_module_is_not_changed_by_xml_base()
        => Check("base=mem://other/ module=mem://app/main.xsl access=ReadDocument",
            (await Run(Module($"<w xml:base=\"mem://other/\">{SourceDocument}</w>"), new() { ["s.xml"] = "<s>ok</s>" })).Requests);

    [Fact]
    public async Task A_document_call_names_the_stylesheet()
        => Check("name=s.xml base=mem://app/main.xsl module=mem://app/main.xsl access=ReadDocument",
            (await Run(Module("<xsl:value-of select=\"doc('s.xml')\"/>"), new() { ["s.xml"] = "<s>ok</s>" })).Requests);

    private const string EntityModule =
        "<!DOCTYPE xsl:stylesheet [<!ENTITY e SYSTEM \"e.ent\">]>\n" +
        "<xsl:stylesheet version=\"3.0\" xmlns:xsl=\"http://www.w3.org/1999/XSL/Transform\"><xsl:template name=\"xsl:initial-template\"><out>&e;</out></xsl:template></xsl:stylesheet>";

    // Every request for the entity names the module: a module can be read more than once.
    private void CheckEvery(string name, string expectedEnd, IReadOnlyList<string> requests)
    {
        var named = requests.Where(r => r.StartsWith($"name={name} ", StringComparison.Ordinal)).ToList();
        output.WriteLine($"{name} requests: {named.Count}");
        if (named.Count < 1 || !named.All(r => r.EndsWith(expectedEnd, StringComparison.Ordinal)))
            Assert.Fail($"expected every {name} request (at least one) to end with: {expectedEnd}\ncount: {named.Count}\nactual: " +
                string.Join("\n", requests));
    }

    [Fact]
    public async Task An_entity_request_names_the_stylesheet_module()
        => CheckEvery("e.ent", "module=mem://app/main.xsl access=ReadDocument",
            (await Run(EntityModule, new() { ["e.ent"] = "" }, dtd: true)).Requests);

    [Fact]
    public async Task An_entity_request_names_the_imported_module()
        => CheckEvery("e.ent", "module=mem://app/lib/m.xsl access=ReadDocument",
            (await Run(Import, new() { ["lib/m.xsl"] = EntityModule, ["lib/e.ent"] = "" }, dtd: true)).Requests);
}
