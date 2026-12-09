using System.Xml.Linq;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.Xslt.Ast;

namespace PhoenixmlDb.Xslt.Engine;

public sealed partial class StylesheetParser
{
    private static readonly XNamespace Xsd = "http://www.w3.org/2001/XMLSchema";

    /// <summary>
    /// The member types of a plain union type that a schema of this package defines, as
    /// expanded names: <c>&lt;xs:simpleType name="u1"&gt;&lt;xs:union memberTypes="xs:date xs:time"/&gt;</c>
    /// gives {date, time} in the XSD namespace. Null when the type is not such a union of named
    /// types in a schema the package imports (inline, or at a location the package can read).
    /// Each location that was not read is added to <paramref name="notRead"/> with the reason.
    /// </summary>
    private HashSet<string>? UnionMemberTypes(XdmSequenceType type, XsltStylesheet package, List<string> notRead)
    {
        if (type.SchemaTypeLocalName is not { } local)
            return null;
        var targetNamespace = type.SchemaTypeNamespace ?? "";
        foreach (var import in SchemaImportsOf(package))
        {
            foreach (var schema in SchemaDocuments(import, notRead))
            {
                if ((schema.Attribute("targetNamespace")?.Value ?? "") != targetNamespace)
                    continue;
                var simpleType = schema.Elements(Xsd + "simpleType").FirstOrDefault(t => t.Attribute("name")?.Value == local);
                if (simpleType?.Element(Xsd + "union") is not { } union
                    || union.Elements(Xsd + "simpleType").Any()
                    || union.Attribute("memberTypes")?.Value is not { } memberTypes)
                    continue;
                var members = new HashSet<string>(StringComparer.Ordinal);
                foreach (var member in memberTypes.Split((char[])[' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                {
                    var colon = member.IndexOf(':', StringComparison.Ordinal);
                    var memberNamespace = colon > 0
                        ? union.GetNamespaceOfPrefix(member[..colon])?.NamespaceName
                        : union.GetDefaultNamespace().NamespaceName;
                    if (memberNamespace is null)
                        return null;
                    members.Add("Q{" + memberNamespace + "}" + (colon > 0 ? member[(colon + 1)..] : member));
                }
                return members;
            }
        }
        return null;
    }

    private static IEnumerable<XsltSchemaImport> SchemaImportsOf(XsltStylesheet stylesheet)
    {
        foreach (var import in stylesheet.SchemaImports)
            yield return import;
        foreach (var module in stylesheet.Includes.Concat(stylesheet.Imports))
            foreach (var import in SchemaImportsOf(module))
                yield return import;
    }

    private IEnumerable<XElement> SchemaDocuments(XsltSchemaImport import, List<string> notRead)
    {
        if (import.InlineSchema is { } inline)
        {
            XElement? parsed = null;
            try { parsed = XElement.Parse(inline); }
            catch (System.Xml.XmlException) { }
            if (parsed is not null)
                yield return parsed;
        }
        foreach (var location in import.SchemaLocations)
        {
            XElement? loaded = null;
            if (ResourcePolicy is { } policy)
                loaded = ReadSchemaDocument(policy, import, location, notRead);
            else
            {
                try
                {
                    var uri = import.ModuleUri is { } baseUri ? new Uri(baseUri, location) : new Uri(location, UriKind.RelativeOrAbsolute);
                    if (uri.IsAbsoluteUri && uri.IsFile && File.Exists(uri.LocalPath))
                        loaded = XElement.Load(uri.LocalPath);
                }
                catch (Exception e) when (e is UriFormatException or IOException or System.Xml.XmlException or UnauthorizedAccessException)
                {
                }
            }
            if (loaded is not null)
                yield return loaded;
        }
    }

    /// <summary>
    /// A schema document at <paramref name="location"/> as the resource policy lets this
    /// compile read it: the host's content first, with the importing module as the caller, as
    /// the schema import asks for it; otherwise a file the policy allows. Null, with the reason
    /// added to <paramref name="notRead"/>, when it is not read.
    /// </summary>
    private static XElement? ReadSchemaDocument(PhoenixmlDb.XQuery.Security.ResourcePolicy policy, XsltSchemaImport import,
        string location, List<string> notRead)
    {
        Uri uri;
        try
        {
            uri = import.ModuleUri is { } baseUri ? new Uri(baseUri, location) : new Uri(location, UriKind.RelativeOrAbsolute);
        }
        catch (UriFormatException e)
        {
            notRead.Add($"schema location '{location}' was not read: {e.Message}");
            return null;
        }
        if (!uri.IsAbsoluteUri)
        {
            notRead.Add($"schema location '{location}' was not read: it is a relative name and there is no base URI");
            return null;
        }
        var name = uri.AbsoluteUri;
        using var stream = OpenSchemaDocument(policy, import, uri, name, notRead);
        if (stream is null)
            return null;
        try
        {
            using var reader = System.Xml.XmlReader.Create(stream,
                new System.Xml.XmlReaderSettings { DtdProcessing = System.Xml.DtdProcessing.Prohibit, XmlResolver = null });
            return XElement.Load(reader);
        }
        catch (System.Xml.XmlException e)
        {
            notRead.Add($"schema location '{name}' was not XML: {e.Message}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            notRead.Add($"schema location '{name}' was not read: {e.GetType().Name}: {e.Message}");
        }
        return null;
    }

    /// <summary>
    /// The content at <paramref name="uri"/>, opened for <see cref="ReadSchemaDocument"/>: the
    /// host's content first, otherwise a file the policy allows. Null, with the reason added to
    /// <paramref name="notRead"/>, when it is not opened. The caller disposes the stream.
    /// </summary>
    private static Stream? OpenSchemaDocument(PhoenixmlDb.XQuery.Security.ResourcePolicy policy, XsltSchemaImport import,
        Uri uri, string name, List<string> notRead)
    {
        const PhoenixmlDb.XQuery.Security.ResourceAccessKind access = PhoenixmlDb.XQuery.Security.ResourceAccessKind.ImportStylesheet;
        try
        {
            if (PhoenixmlDb.XQuery.Security.ResourceGate.HostContent(policy, name,
                    new PhoenixmlDb.XQuery.Security.ResourceCaller(null, import.ModuleUri), access) is { } content)
                return content.OpenStream();
        }
        // The gate's own refusal (a resolver that is the only source did not supply it) and a
        // refusal the host's resolver throws itself both arrive here; the message says which.
        catch (PhoenixmlDb.XQuery.Security.ResourceAccessDeniedException e)
        {
            notRead.Add($"schema location '{name}' was refused: {e.Message}");
            return null;
        }
        // The exceptions the schema import takes as a failed load of the same location, so one
        // host failure gives one error whichever check meets it first. TaskCanceledException is
        // among them: no cancellation token is passed here, so it can only be the host's timeout.
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Xml.XmlException
                                       or System.Net.Http.HttpRequestException or System.Net.WebException
                                       or TaskCanceledException or UriFormatException or NotSupportedException)
        {
            notRead.Add($"schema location '{name}' was not read: host error {e.GetType().Name}: {e.Message}");
            return null;
        }
        if (!uri.IsFile)
        {
            notRead.Add($"schema location '{name}' was not read: scheme '{uri.Scheme}' is not read by this check");
            return null;
        }
        // The policy judges the path before anything is opened, so a refused file and a
        // missing one give the same answer.
        if (policy.TryAuthorize(name, access) is not { } authorized)
        {
            notRead.Add($"schema location '{name}' was refused by the resource policy");
            return null;
        }
        try
        {
            return PhoenixmlDb.XQuery.Security.AuthorizedFile.OpenRead(policy, authorized, access, name);
        }
        catch (PhoenixmlDb.XQuery.Security.ResourceAccessDeniedException)
        {
            notRead.Add($"schema location '{name}' was refused by the resource policy");
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            notRead.Add($"schema location '{name}' was not found");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            notRead.Add($"schema location '{name}' was not read: {e.GetType().Name}: {e.Message}");
        }
        return null;
    }
}
