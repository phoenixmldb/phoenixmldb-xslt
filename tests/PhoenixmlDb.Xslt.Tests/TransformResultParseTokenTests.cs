using System.Reflection;
using System.Xml;
using PhoenixmlDb.XQuery;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// fn:transform builds the tree of a result in the calling query: the result parse gets the query's
/// cancellation, and a text that only the second parse refuses is FODC0006 in the same form as before.
/// The parse is reached directly (it is private), with or without the token, so this class runs on both.
/// </summary>
public class TransformResultParseTokenTests
{
    private static readonly MethodInfo Parse = typeof(XsltTransformProvider)
        .GetMethod("ParseResultToXdmAsync", BindingFlags.NonPublic | BindingFlags.Static)
        ?? throw new InvalidOperationException("XsltTransformProvider.ParseResultToXdmAsync was not found.");

    private static async Task<object?> ParseResult(string xml, CancellationToken token)
    {
        object?[] args = Parse.GetParameters().Length switch
        {
            6 => [xml, new XdmDocumentStore(), null, null, null, token],
            4 => [xml, new XdmDocumentStore(), null, token],
            _ => [xml, new XdmDocumentStore(), null],
        };
        try
        {
            return await ((ValueTask<object?>)Parse.Invoke(null, args)!).ConfigureAwait(false);
        }
        catch (TargetInvocationException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }

    private static async Task<string> Outcome(Func<Task<object?>> run)
    {
        try
        {
            var result = await run();
            return result switch
            {
                PhoenixmlDb.Xdm.Nodes.XdmDocument => "a document",
                string => "the text",
                null => "nothing",
                _ => result.GetType().Name,
            };
        }
#pragma warning disable CA1031 // any failure is the outcome under test
        catch (Exception e)
#pragma warning restore CA1031
        {
            return e.GetType().FullName!;
        }
    }

    [Fact]
    public async Task A_result_parse_with_a_cancelled_query_stops()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var stopped = await Outcome(() => ParseResult("<r><a/></r>", cancelled.Token));
        var live = await Outcome(() => ParseResult("<r><a/></r>", CancellationToken.None));
        Assert.Equal("cancelled=System.OperationCanceledException live=a document", $"cancelled={stopped} live={live}");
    }

    [Fact]
    public async Task A_result_that_only_the_second_parse_refuses_is_FODC0006_as_before()
    {
        // The first parse (XmlDocument.LoadXml) does not check characters; the second reads as
        // fn:parse-xml does, and refuses the character reference to U+0001.
        const string xml = "<r>&#1;</r>";
        var first = new XmlDocument { PreserveWhitespace = true };
        first.LoadXml(xml);
        string oracle;
        try
        {
            var doc = new XmlDocument { PreserveWhitespace = true };
            using var reader = XmlReader.Create(new StringReader(xml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Parse, MaxCharactersFromEntities = 1_000_000 });
            doc.Load(reader);
            oracle = "(accepted)";
        }
        catch (XmlException e)
        {
            oracle = e.Message;
        }

        var error = await Assert.ThrowsAnyAsync<Exception>(() => ParseResult(xml, CancellationToken.None));
        var q = error as PhoenixmlDb.XQuery.Functions.XQueryException;
        Assert.Equal("type=PhoenixmlDb.XQuery.Functions.XQueryException code=FODC0006 prefix=(none) ns=(none) inner=(none) message=same",
            $"type={error.GetType().FullName} code={q?.ErrorCode} prefix={q?.ErrorPrefix ?? "(none)"} ns={q?.ErrorNamespaceUri ?? "(none)"} "
            + $"inner={error.InnerException?.GetType().Name ?? "(none)"} message={(error.Message == "Error parsing XML: " + oracle ? "same" : error.Message)}");
    }
}
