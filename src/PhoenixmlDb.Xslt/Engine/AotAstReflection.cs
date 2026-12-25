using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace PhoenixmlDb.Xslt.Engine;

internal static class AotAstReflection
{
    internal const string PublicPropertiesJustification =
        "The reflected values are the closed XSLT/XQuery AST graph built by the parser. " +
        "The engine's instruction visitors and execution methods keep the concrete nodes and " +
        "their public AST properties; analyses use reflection only to include newly added " +
        "public children without duplicating every traversal.";

    internal const string ReferenceFieldsJustification =
        "The name-resolution walk reflects the closed XSLT/XQuery AST graph. The referenced " +
        "field types are reached through parser-created instructions that execution retains; " +
        "separate tests verify name resolution across nested AST containers.";

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075:DynamicallyAccessedMembers",
        Justification = PublicPropertiesJustification)]
    public static PropertyInfo[] PublicProperties(object node) =>
        node.GetType().GetProperties(
            BindingFlags.Public | BindingFlags.Instance);

    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2070:DynamicallyAccessedMembers",
        Justification = ReferenceFieldsJustification)]
    [UnconditionalSuppressMessage(
        "Trimming",
        "IL2075:DynamicallyAccessedMembers",
        Justification = ReferenceFieldsJustification)]
    public static IEnumerable<FieldInfo> ReferenceFields(Type root)
    {
        for (var type = root; type is not null && type != typeof(object); type = type.BaseType)
            foreach (var field in type.GetFields(
                         BindingFlags.Instance |
                         BindingFlags.Public |
                         BindingFlags.NonPublic |
                         BindingFlags.DeclaredOnly))
                if (!field.FieldType.IsValueType &&
                    field.FieldType != typeof(string) &&
                    field.FieldType != typeof(Uri))
                    yield return field;
    }
}
