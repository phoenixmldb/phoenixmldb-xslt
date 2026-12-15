using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xdm.Parsing;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// The ID, IDREF and IDREFS types that a DTD's attribute-list declarations give attributes, in a
/// document read by the transformer: id, element-with-id and idref find them on every route, also
/// when the DTD declares only the attribute list (XML 1.0 section 3.3). The types are the ones
/// PhoenixmlDb.Core's XmlDocumentParser gives, except where a declaration uses a
/// parameter-entity reference.
/// </summary>
public sealed class DtdAttributeTypeTests
{
    private const string Body = "<r><e id='A'/><e id='B' own='A'/><e id='C' ref='A B'/></r>";
    private const string AttributeList = "<!ATTLIST e id ID #IMPLIED own IDREF #IMPLIED ref IDREFS #IMPLIED>";

    private static string Source(string shape) => shape switch
    {
        "attribute-list-only" => "<!DOCTYPE r [" + AttributeList + "]>" + Body,
        "full" => "<!DOCTYPE r [<!ELEMENT r (e*)><!ELEMENT e EMPTY>" + AttributeList + "]>" + Body,
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    private const string Items =
        "<xsl:value-of select=\"'id=' || string-join(id(('A', 'C'), $d)/@id, ' ')\"/>"
        + "<xsl:value-of select=\"'|element-with-id=' || string-join(element-with-id(('A', 'B'), $d)/@id, ' ')\"/>"
        + "<xsl:value-of select=\"'|idref(A)=' || string-join(idref('A', $d)/../@id, ' ')\"/>"
        + "<xsl:value-of select=\"'|idref(B)=' || string-join(idref('B', $d)/../@id, ' ')\"/>";

    private static string Sheet(string binding) =>
        "<xsl:stylesheet version='3.0' xmlns:xsl='http://www.w3.org/1999/XSL/Transform'>"
        + "<xsl:template match='/'>" + binding + Items + "</xsl:template>"
        + "<xsl:template name='xsl:initial-template'>" + binding + Items + "</xsl:template></xsl:stylesheet>";

    [Theory]
    [InlineData("attribute-list-only", "source")]
    [InlineData("attribute-list-only", "doc")]
    [InlineData("full", "source")]
    [InlineData("full", "doc")]
    public async Task Declared_ID_and_IDREF_attributes_are_found(string shape, string route)
    {
        var dir = Path.Combine(Path.GetTempPath(), "phx-dtd-types-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var transformer = new XsltTransformer { AllowDtdProcessing = true };
            string result;
            if (route == "source")
            {
                await transformer.LoadStylesheetAsync(Sheet("<xsl:variable name='d' select='/'/>"));
                result = await transformer.TransformAsync(Source(shape));
            }
            else
            {
                var file = Path.Combine(dir, "source.xml");
                await File.WriteAllTextAsync(file, Source(shape));
                await transformer.LoadStylesheetAsync(Sheet($"<xsl:variable name='d' select=\"doc('{new Uri(file).AbsoluteUri}')\"/>"));
                result = await transformer.TransformAsync((string?)null);
            }
            result.Should().EndWith("id=A C|element-with-id=A B|idref(A)=B C|idref(B)=C");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    public static TheoryData<string, string> Shapes => new()
    {
        { "attribute list only", "<!DOCTYPE r [<!ATTLIST e id ID #IMPLIED own IDREF #IMPLIED ref IDREFS #IMPLIED>]>" + Body },
        { "elements declared", "<!DOCTYPE r [<!ELEMENT r (e*)><!ELEMENT e EMPTY><!ATTLIST e id ID #IMPLIED own IDREF #IMPLIED ref IDREFS #IMPLIED>]>" + Body },
        { "enumeration, fixed and required defaults", "<!DOCTYPE r [<!ATTLIST e kind (x|y) 'x' v CDATA #FIXED 'f' id ID #REQUIRED own IDREF #IMPLIED ref IDREFS #IMPLIED>]><r><e id='A' kind='y' v='f'/><e id='B' own='A' v='f'/><e id='C' ref='A B' v='f'/></r>" },
        { "two lists for one element, the first binds", "<!DOCTYPE r [<!ATTLIST e id ID #IMPLIED><!ATTLIST e id CDATA #IMPLIED own IDREF #IMPLIED ref IDREFS #IMPLIED>]>" + Body },
        { "a list in a comment is not read", "<!DOCTYPE r [<!-- <!ATTLIST e own ID #IMPLIED> --><!ATTLIST e id ID #IMPLIED ref IDREFS #IMPLIED>]>" + Body },
        { "quoted '>' in a default and in an entity value", "<!DOCTYPE r [<!ENTITY t 'a > b'><!ATTLIST e note CDATA 'x > y' id ID #IMPLIED own IDREF #IMPLIED ref IDREFS #IMPLIED>]>" + Body },
        { "prefixed names", "<!DOCTYPE p:r [<!ATTLIST p:e p:id ID #IMPLIED p:ref IDREFS #IMPLIED>]><p:r xmlns:p='urn:p'><p:e p:id='A'/><p:e p:id='C' p:ref='A'/></p:r>" },
        { "notation type", "<!DOCTYPE r [<!NOTATION n SYSTEM 'n'><!ATTLIST e fmt NOTATION (n) #IMPLIED id ID #IMPLIED ref IDREFS #IMPLIED>]><r><e id='A' fmt='n'/><e id='C' ref='A'/></r>" },
        { "elements of other names", "<!DOCTYPE r [<!ATTLIST f id ID #IMPLIED><!ATTLIST e ref IDREFS #IMPLIED>]><r><e id='A'/><f id='B'/><e ref='B'/></r>" },
    };

    [Theory]
    [MemberData(nameof(Shapes))]
    public void Attribute_types_are_the_ones_the_core_parser_gives(string shape, string xml)
    {
        _ = shape;
        Types(TransformerTree(xml)).Should().Equal(Types(CoreTree(xml)));
    }

    [Fact]
    public void A_declaration_in_a_parameter_entity_is_typed_by_the_core_parser_only()
    {
        const string xml = "<!DOCTYPE r [<!ENTITY % d '<!ATTLIST e id ID #IMPLIED>'>%d;]><r><e id='A'/></r>";
        Types(CoreTree(xml)).Should().Equal("e/@id ID");
        Types(TransformerTree(xml)).Should().Equal(["e/@id -"],
            "the transformer reads declarations from the text of the internal subset, which holds the reference, not the declaration it stands for");
    }

    private static List<(XdmElement Element, XdmAttribute Attribute)> TransformerTree(string xml)
    {
        var store = new XdmInMemoryStore();
        var document = XsltTransformEngine.ConvertToXdm(XsltTransformEngine.LoadExternalXml(xml), store);
        var found = new List<(XdmElement, XdmAttribute)>();
        void Walk(XdmNode node)
        {
            var children = node switch { XdmDocument d => d.Children, XdmElement e => e.Children, _ => (IReadOnlyList<NodeId>)[] };
            if (node is XdmElement element)
                foreach (var id in element.Attributes)
                    if (store.GetNode(id) is XdmAttribute attribute)
                        found.Add((element, attribute));
            foreach (var id in children)
                if (store.GetNode(id) is { } child)
                    Walk(child);
        }
        Walk(document);
        return found;
    }

    private static List<(XdmElement Element, XdmAttribute Attribute)> CoreTree(string xml)
    {
        var namespaces = new XdmInMemoryStore();
        var result = new XmlDocumentParser(new DocumentId(1), new NodeId(1), namespaces.InternNamespace).Parse(xml);
        var byId = result.Nodes.ToDictionary(n => n.Id);
        return result.Nodes.OfType<XdmAttribute>()
            .Select(a => ((XdmElement)byId[a.Parent!.Value], a))
            .ToList();
    }

    private static List<string> Types(List<(XdmElement Element, XdmAttribute Attribute)> attributes)
        => attributes
            .Select(p => $"{Qualified(p.Element.Prefix, p.Element.LocalName)}/@{Qualified(p.Attribute.Prefix, p.Attribute.LocalName)} "
                + (p.Attribute.IsId ? "ID" : p.Attribute.IsIdRef ? "IDREF" : "-"))
            .Order(StringComparer.Ordinal)
            .ToList();

    private static string Qualified(string? prefix, string local) => string.IsNullOrEmpty(prefix) ? local : prefix + ":" + local;
}
