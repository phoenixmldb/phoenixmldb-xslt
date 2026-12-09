using System.Collections;
using System.Reflection;
using System.Runtime.CompilerServices;
using AwesomeAssertions;
using PhoenixmlDb.Xslt.Ast;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// <see cref="StreamingSubtreeBufferDetector.RequiresSubtreeBuffer"/> keeps its answer per body
/// in a static table that every transformation of a compiled stylesheet shares. Two
/// transformations can scan the same body at the same time: the entry the first one publishes
/// is in the table before the second one finishes its scan. The second one keeps that entry.
/// The tests publish the entry from the scan itself, so no second thread is needed. Each test
/// makes its own body: the table compares keys by reference, so no entry is shared between tests.
/// </summary>
public sealed class SubtreeBufferScanTableTests
{
    [Fact]
    public void An_entry_published_during_the_scan_is_the_answer()
    {
        // The body holds no instruction, so its own scan gives false. Its list publishes true
        // for the body when the scan starts, as a second transformation would.
        var instructions = new PublishingInstructions();
        var body = new XsltSequenceConstructor { Instructions = instructions };
        instructions.Body = body;

        StreamingSubtreeBufferDetector.RequiresSubtreeBuffer(body)
            .Should().BeTrue("the entry another scan published is kept");
        instructions.Published.Should().BeTrue("the scan read the list");
    }

    [Fact]
    public void An_entry_published_before_the_call_is_the_answer()
    {
        var body = new XsltSequenceConstructor { Instructions = [] };
        StorePublished(body, true);

        StreamingSubtreeBufferDetector.RequiresSubtreeBuffer(body).Should().BeTrue();
    }

    [Fact]
    public void A_body_with_no_entry_is_scanned_once_and_keeps_its_answer()
    {
        var body = new XsltSequenceConstructor { Instructions = [] };

        StreamingSubtreeBufferDetector.RequiresSubtreeBuffer(body).Should().BeFalse();
        StreamingSubtreeBufferDetector.RequiresSubtreeBuffer(body).Should().BeFalse();
    }

    /// <summary>Puts <paramref name="value"/> in the detector's table for <paramref name="body"/>.</summary>
    private static void StorePublished(XsltSequenceConstructor body, bool value)
    {
        var table = StaticField("_cache") as ConditionalWeakTable<XsltSequenceConstructor, object>;
        table.Should().NotBeNull("_cache is a ConditionalWeakTable<XsltSequenceConstructor, object>");
        // The detector compares an entry with its own boxed true, so the entry is that box.
        var box = StaticField(value ? "_trueBox" : "_falseBox");
        box.Should().Be(value);
        table!.AddOrUpdate(body, box!);
    }

    private static object? StaticField(string name)
    {
        var field = typeof(StreamingSubtreeBufferDetector).GetField(name, BindingFlags.NonPublic | BindingFlags.Static);
        field.Should().NotBeNull($"the detector has the private static field {name}");
        return field!.GetValue(null);
    }

    /// <summary>
    /// An empty list that, when it is first read, publishes true for its body: once only.
    /// </summary>
    private sealed class PublishingInstructions : IReadOnlyList<XsltInstruction>
    {
        public XsltSequenceConstructor? Body { get; set; }

        public bool Published { get; private set; }

        public int Count => 0;

        public XsltInstruction this[int index] => throw new ArgumentOutOfRangeException(nameof(index));

        public IEnumerator<XsltInstruction> GetEnumerator()
        {
            if (!Published)
            {
                Published = true;
                StorePublished(Body!, true);
            }
            return Enumerable.Empty<XsltInstruction>().GetEnumerator();
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
