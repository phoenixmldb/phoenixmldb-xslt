using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;

namespace PhoenixmlDb.Xslt.Engine;

/// <summary>Runs an <see cref="XsltHostFunction"/> as a function of the transformation's library.</summary>
internal sealed class XsltHostFunctionAdapter : XQueryFunction
{
    private readonly XsltHostFunction _host;

    public XsltHostFunctionAdapter(XsltHostFunction host, QName name)
    {
        _host = host;
        Name = name;
        Parameters = Enumerable.Range(0, host.Arity)
            .Select(i => new FunctionParameterDef
            {
                Name = new QName(NamespaceId.None, $"arg{i + 1}"),
                Type = XdmSequenceType.ZeroOrMoreItems,
            })
            .ToList();
    }

    public override QName Name { get; }
    public override XdmSequenceType ReturnType => XdmSequenceType.ZeroOrMoreItems;
    public override IReadOnlyList<FunctionParameterDef> Parameters { get; }

    public override ValueTask<object?> InvokeAsync(IReadOnlyList<object?> arguments, PhoenixmlDb.XQuery.Ast.ExecutionContext context)
        => ValueTask.FromResult(_host.Invoke(arguments));
}
