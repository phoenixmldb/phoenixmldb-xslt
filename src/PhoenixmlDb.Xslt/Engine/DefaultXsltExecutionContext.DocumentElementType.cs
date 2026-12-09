using PhoenixmlDb.Xdm.Nodes;

namespace PhoenixmlDb.Xslt.Engine;

internal sealed partial class DefaultXsltExecutionContext
{
    /// <summary>
    /// Whether <paramref name="attribute"/> has the name of an attribute(name) type: the local name and,
    /// when the type has one, the namespace, read in the attribute's own store. A declared attribute
    /// type was tested by kind only.
    /// </summary>
    private bool AttributeNameMatches(XdmAttribute attribute, PhoenixmlDb.XQuery.Ast.XdmSequenceType type)
    {
        if (type.AttributeName != null && attribute.LocalName != type.AttributeName)
            return false;
        if (type.AttributeNamespace == null)
            return true;
        var storeless = StorelessPolicy.RunCreated(_nodeStore);
        return (OwnerReader.UriOf(attribute, attribute.Namespace, storeless) ?? "") == type.AttributeNamespace;
    }

    /// <summary>
    /// Whether the element of <paramref name="doc"/> is in <paramref name="ns"/> (null: any), read in the
    /// document's own store. A declared document-node(element(p:d)) tested only the local name d.
    /// </summary>
    private bool DocumentElementInNamespace(XdmDocument doc, string? ns)
    {
        if (ns == null)
            return true;
        var storeless = StorelessPolicy.RunCreated(_nodeStore);
        return doc.DocumentElement is { } id
            && OwnerReader.Related(doc, id, storeless) is XdmElement element
            && (OwnerReader.UriOf(element, element.Namespace, storeless) ?? "") == ns;
    }
}
