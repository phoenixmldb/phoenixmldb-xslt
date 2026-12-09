using PhoenixmlDb.XQuery.Ast;

namespace PhoenixmlDb.Xslt.Engine;

/// <summary>
/// Calls written with keyword arguments (<c>name := value</c>) as the streaming analysis reads
/// them. The calls are not changed: the planner puts the arguments in parameter order for the
/// plan only (QueryOptimizer.PositionalArguments), so the analysis sees them as written.
/// </summary>
/// <remarks>
/// A reader that treats every argument alike reads <see cref="Operand"/> of each. A reader that
/// reads an argument by its position does not recognise a call with keyword arguments. That is
/// safe because a template or xsl:source-document body that holds a keyword argument never
/// streams (<see cref="StreamedBodyShape"/>).
/// </remarks>
internal static class KeywordArguments
{
    /// <summary>The value an argument supplies: the value of a keyword argument, else itself.</summary>
    public static XQueryExpression Operand(XQueryExpression argument)
        => argument is KeywordArgument keyword ? keyword.Value : argument;

    /// <summary>Whether a call has an argument written as <c>name := value</c>.</summary>
    public static bool HasKeyword(FunctionCallExpression call)
    {
        foreach (var argument in call.Arguments)
        {
            if (argument is KeywordArgument)
                return true;
        }
        return false;
    }

    /// <summary>Whether an expression is a call with an argument written as <c>name := value</c>.</summary>
    public static bool IsKeywordCall(XQueryExpression? expression)
        => expression is FunctionCallExpression call && HasKeyword(call);
}
