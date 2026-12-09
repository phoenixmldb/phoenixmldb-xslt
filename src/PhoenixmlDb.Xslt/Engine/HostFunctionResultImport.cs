using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;

namespace PhoenixmlDb.Xslt.Engine;

/// <summary>
/// A function a host registered (on <see cref="PhoenixmlDb.XQuery.Functions.FunctionLibrary.Standard"/>), as a run
/// calls it: its result enters the run as the values of every other entry route do, through
/// <see cref="DefaultXsltExecutionContext.ImportEntryValue"/>. A node of another store that it returned was read in
/// the run's store under its own ids, by fn:id, fn:key, fn:deep-equal, name tests and the namespace context of
/// xsl:evaluate. The functions of the engine (this assembly and the XQuery one) are not wrapped: they give
/// nodes of the run.
/// </summary>
internal sealed class HostFunctionResultImport : XQueryFunction
{
    private readonly XQueryFunction _inner;
    private readonly DefaultXsltExecutionContext _run;

    private HostFunctionResultImport(XQueryFunction inner, DefaultXsltExecutionContext run)
    {
        _inner = inner;
        _run = run;
    }

    /// <summary><paramref name="function"/>, wrapped when a host registered it.</summary>
    internal static XQueryFunction For(XQueryFunction function, DefaultXsltExecutionContext run)
    {
        var assembly = function.GetType().Assembly;
        return assembly == typeof(XQueryFunction).Assembly || assembly == typeof(HostFunctionResultImport).Assembly
            ? function
            : new HostFunctionResultImport(function, run);
    }

    public override QName Name => _inner.Name;

    public override XdmSequenceType ReturnType => _inner.ReturnType;

    public override IReadOnlyList<FunctionParameterDef> Parameters => _inner.Parameters;

    public override bool IsVariadic => _inner.IsVariadic;

    public override int MinArity => _inner.MinArity;

    public override int MaxArity => _inner.MaxArity;

    public override string? DynamicCallErrorCode => _inner.DynamicCallErrorCode;

    public override bool IsAnonymous => _inner.IsAnonymous;

    internal override bool IsUpdating => _inner.IsUpdating;

    public override XQueryFunction BindCreationContext(PhoenixmlDb.XQuery.Ast.ExecutionContext context)
    {
        var bound = _inner.BindCreationContext(context);
        return ReferenceEquals(bound, _inner) ? this : new HostFunctionResultImport(bound, _run);
    }

    public override async ValueTask<object?> InvokeAsync(IReadOnlyList<object?> arguments, PhoenixmlDb.XQuery.Ast.ExecutionContext context)
        => _run.ImportEntryValue(await _inner.InvokeAsync(arguments, context).ConfigureAwait(false));
}
