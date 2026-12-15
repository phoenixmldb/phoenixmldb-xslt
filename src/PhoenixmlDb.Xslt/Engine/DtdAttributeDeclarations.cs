using System.Runtime.CompilerServices;
using System.Xml;

namespace PhoenixmlDb.Xslt.Engine;

/// <summary>
/// The ID, IDREF and IDREFS attribute types that the attribute-list declarations of a document's
/// internal DTD subset give, read from the subset's text. An attribute-list declaration types an
/// attribute also when the DTD does not declare its element (XML 1.0 section 3.3);
/// <see cref="XmlDocument.GetElementById"/> finds an ID only for a declared element, and System.Xml
/// has no public member for the declared types. The first declaration of an attribute binds.
/// </summary>
/// <remarks>
/// A declaration that a parameter-entity reference between declarations stands for is not read:
/// the subset's text holds the reference, not the replacement text. PhoenixmlDb.Core's
/// XmlDocumentParser reads such a declaration; these documents differ there.
/// </remarks>
internal static class DtdAttributeDeclarations
{
    internal enum Kind
    {
        Other,
        Id,
        IdRef,
    }

    private static readonly ConditionalWeakTable<XmlDocument, Dictionary<(string Element, string Attribute), Kind>> Read = new();

    /// <summary>The declared kind of <paramref name="attribute"/> (by the qualified names as written).</summary>
    internal static Kind KindOf(XmlAttribute attribute)
    {
        if (attribute.OwnerElement is not { } element
            || attribute.OwnerDocument?.DocumentType?.InternalSubset is not { Length: > 0 } subset)
            return Kind.Other;
        var kinds = Read.GetValue(attribute.OwnerDocument, _ => Parse(subset));
        return kinds.TryGetValue((element.Name, attribute.Name), out var kind) ? kind : Kind.Other;
    }

    /// <summary>The attribute kinds the attribute-list declarations of <paramref name="subset"/> give.</summary>
    internal static Dictionary<(string Element, string Attribute), Kind> Parse(string subset)
    {
        var kinds = new Dictionary<(string Element, string Attribute), Kind>();
        var i = 0;
        while (i < subset.Length)
        {
            if (At(subset, i, "<!--"))
                i = After(subset, i + 4, "-->");
            else if (At(subset, i, "<?"))
                i = After(subset, i + 2, "?>");
            else if (At(subset, i, "<!ATTLIST") && i + 9 < subset.Length && IsSpace(subset[i + 9]))
                i = AttributeList(subset, i + 9, kinds);
            else if (At(subset, i, "<!"))
                i = DeclarationEnd(subset, i + 2);
            else
                i++;
        }
        return kinds;
    }

    private static int AttributeList(string s, int i, Dictionary<(string Element, string Attribute), Kind> kinds)
    {
        i = SkipSpace(s, i);
        if (i >= s.Length || s[i] == '%')
            return DeclarationEnd(s, i);
        var element = Name(s, ref i);
        while (true)
        {
            i = SkipSpace(s, i);
            if (i >= s.Length)
                return i;
            if (s[i] == '>')
                return i + 1;
            if (s[i] == '%')
                return DeclarationEnd(s, i);
            var attribute = Name(s, ref i);
            i = SkipSpace(s, i);
            if (i >= s.Length || s[i] == '%')
                return DeclarationEnd(s, i);
            var kind = Kind.Other;
            if (s[i] == '(')
            {
                i = After(s, i + 1, ")");
            }
            else
            {
                var type = Name(s, ref i);
                kind = type switch
                {
                    "ID" => Kind.Id,
                    "IDREF" or "IDREFS" => Kind.IdRef,
                    _ => Kind.Other,
                };
                if (type == "NOTATION")
                {
                    i = SkipSpace(s, i);
                    if (i < s.Length && s[i] == '(')
                        i = After(s, i + 1, ")");
                }
            }
            i = SkipSpace(s, i);
            if (i >= s.Length || s[i] == '%')
                return DeclarationEnd(s, i);
            if (s[i] == '#')
            {
                var keyword = Name(s, ref i);
                if (keyword == "#FIXED")
                {
                    i = SkipSpace(s, i);
                    i = Quoted(s, i);
                }
            }
            else
            {
                i = Quoted(s, i);
            }
            if (element.Length > 0 && attribute.Length > 0)
                kinds.TryAdd((element, attribute), kind);
        }
    }

    private static bool At(string s, int i, string text) => string.CompareOrdinal(s, i, text, 0, text.Length) == 0;

    private static bool IsSpace(char c) => c is ' ' or '\t' or '\r' or '\n';

    private static int SkipSpace(string s, int i)
    {
        while (i < s.Length && IsSpace(s[i]))
            i++;
        return i;
    }

    private static string Name(string s, ref int i)
    {
        var start = i;
        while (i < s.Length && !IsSpace(s[i]) && s[i] is not ('>' or '(' or '"' or '\''))
            i++;
        return s[start..i];
    }

    private static int Quoted(string s, int i)
    {
        if (i >= s.Length || s[i] is not ('"' or '\''))
            return i;
        var end = s.IndexOf(s[i], i + 1);
        return end < 0 ? s.Length : end + 1;
    }

    private static int After(string s, int i, string close)
    {
        var end = s.IndexOf(close, i, StringComparison.Ordinal);
        return end < 0 ? s.Length : end + close.Length;
    }

    // The end of a markup declaration: the first '>' outside a quoted literal.
    private static int DeclarationEnd(string s, int i)
    {
        while (i < s.Length)
        {
            if (s[i] is '"' or '\'')
                i = Quoted(s, i);
            else if (s[i] == '>')
                return i + 1;
            else
                i++;
        }
        return i;
    }
}
