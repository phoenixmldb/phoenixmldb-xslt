namespace PhoenixmlDb.Xslt;

/// <summary>
/// A function the host application supplies to stylesheets, for
/// <see cref="XsltCompileOptions.HostFunctions"/> and <see cref="XsltTransformer.HostFunctions"/>.
/// The stylesheet reaches it through <see cref="NamespaceUri"/>; it needs no <c>xsl:function</c>.
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1054", Justification = "A namespace URI is an identifier compared as a string, not a resource address.")]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Design", "CA1056", Justification = "A namespace URI is an identifier compared as a string, not a resource address.")]
public sealed class XsltHostFunction
{
    /// <summary>Creates a host function of a fixed arity.</summary>
    /// <param name="namespaceUri">The function's namespace; must not be empty.</param>
    /// <param name="localName">The function's local name.</param>
    /// <param name="arity">The number of arguments.</param>
    /// <param name="invoke">
    /// Called with the arguments as XDM values (a single item, an <c>object?[]</c> for a sequence,
    /// or <c>null</c> for the empty sequence); returns the result in the same form. May run on
    /// several threads at once.
    /// </param>
    public XsltHostFunction(string namespaceUri, string localName, int arity,
        Func<IReadOnlyList<object?>, object?> invoke)
    {
        ArgumentException.ThrowIfNullOrEmpty(namespaceUri);
        ArgumentException.ThrowIfNullOrEmpty(localName);
        ArgumentOutOfRangeException.ThrowIfNegative(arity);
        ArgumentNullException.ThrowIfNull(invoke);
        NamespaceUri = namespaceUri;
        LocalName = localName;
        Arity = arity;
        Invoke = invoke;
    }

    /// <summary>The function's namespace URI.</summary>
    public string NamespaceUri { get; }

    /// <summary>The function's local name.</summary>
    public string LocalName { get; }

    /// <summary>The number of arguments.</summary>
    public int Arity { get; }

    /// <summary>The implementation.</summary>
    public Func<IReadOnlyList<object?>, object?> Invoke { get; }
}
