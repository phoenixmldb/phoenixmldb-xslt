using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.Xslt.Ast;

namespace PhoenixmlDb.Xslt.Engine;

/// <summary>
/// The provisions of XSLT 3.0 §6.6.1 for a mode with typed="strict" or typed="lax", applied when
/// the stylesheet is compiled, with the schemas it imports. They were applied by the first
/// transformation that took its source as a string, with the schemas of that transformer; the
/// other entry points matched by name until then.
/// </summary>
internal static class TypedModePatterns
{
    /// <summary>
    /// Reports XTSE3105, then matches a declared first-step name as schema-element(E). Called
    /// once, before the compiled stylesheet is built and before any transformation shares it.
    /// </summary>
    internal static void Apply(XsltStylesheet stylesheet, PhoenixmlDb.XQuery.ISchemaProvider? schemas)
    {
        if (schemas is null)
            return;
        RequireDeclaredNamesInStrictTypedModes(stylesheet, schemas);
        MatchDeclaredNamesAsSchemaElements(stylesheet, schemas);
    }

    /// <summary>
    /// XTSE3105 (XSLT 3.0 §6.6.1): in a mode with typed="strict", a template rule whose pattern
    /// starts with a step on the child or descendant axis naming an element must name one the
    /// schemas in scope declare. Such a rule could never match a validated node.
    /// </summary>
    private static void RequireDeclaredNamesInStrictTypedModes(XsltStylesheet stylesheet, PhoenixmlDb.XQuery.ISchemaProvider schemas)
    {
        foreach (var template in stylesheet.Templates)
        {
            if (template.Match is not PathPattern { Steps: [var first, ..] }
                || first.Axis is not (Axis.Child or Axis.Descendant)
                || first.NodeTest is not PhoenixmlDb.XQuery.Ast.NameTest { LocalName: not "*" } name
                || name.IsNamespaceWildcard)
                continue;
            var modes = template.Modes.Count > 0 ? template.Modes : [new QName(default, "")];
            foreach (var mode in modes)
            {
                if (stylesheet.Modes.TryGetValue(mode, out var declared) && declared.TypedAttribute == "strict"
                    && !schemas.HasElementDeclaration(name.NamespaceUri ?? "", name.LocalName))
                    throw new XsltException(
                        $"XTSE3105: The pattern of a template rule of a mode with typed=\"strict\" names the element '{name.LocalName}', which the schemas in scope do not declare",
                        template.Body.Location);
            }
        }
    }

    /// <summary>
    /// In a mode with typed="strict" or typed="lax", the element name of the first step of a
    /// template rule's pattern, when the schemas in scope declare it, is matched as
    /// schema-element(E) (XSLT 3.0 §6.6.1): only an element validated against that declaration
    /// matches. An element of that name with another type (one built with xsl:type="xs:string",
    /// W3C match-220/221) does not take the rule meant for the validated ones. A rule that is
    /// also a rule of a mode without the provision keeps its pattern.
    /// </summary>
    private static void MatchDeclaredNamesAsSchemaElements(XsltStylesheet stylesheet, PhoenixmlDb.XQuery.ISchemaProvider schemas)
    {
        foreach (var template in stylesheet.Templates)
        {
            if (template.Match is null)
                continue;
            var modes = template.Modes.Count > 0 ? template.Modes : [new QName(default, "")];
            if (!modes.All(mode => stylesheet.Modes.TryGetValue(mode, out var declared)
                    && declared.TypedAttribute is "strict" or "lax"))
                continue;
            foreach (var branch in template.Match is UnionPattern union ? union.Patterns : [template.Match])
            {
                if (branch is not PathPattern { Steps: List<PatternStep> { Count: > 0 } steps }
                    || steps[0] is not { Axis: Axis.Child or Axis.Descendant, HasTypeTest: false, IsRootFunction: false } first
                    || first.NodeTest is not PhoenixmlDb.XQuery.Ast.NameTest { LocalName: not "*" } name
                    || name.IsNamespaceWildcard
                    || !schemas.HasElementDeclaration(name.NamespaceUri ?? "", name.LocalName))
                    continue;
                var test = new InstanceOfExpression
                {
                    Expression = ContextItemExpression.Instance,
                    TargetType = new XdmSequenceType
                    {
                        ItemType = ItemType.SchemaElement,
                        Occurrence = Occurrence.ExactlyOne,
                        SchemaElementName = name.LocalName,
                        SchemaElementNamespace = name.NamespaceUri ?? "",
                    },
                };
                steps[0] = new PatternStep
                {
                    Axis = first.Axis,
                    NodeTest = first.NodeTest,
                    Predicates = [test, .. first.Predicates],
                    DescendantSeparator = first.DescendantSeparator,
                    IsRootFunction = first.IsRootFunction,
                    HasTypeTest = true,
                };
            }
        }
    }
}
