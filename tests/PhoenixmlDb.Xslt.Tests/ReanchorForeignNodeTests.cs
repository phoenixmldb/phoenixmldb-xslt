using System.Runtime.CompilerServices;
using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.Xslt.Engine;
using Xunit;

namespace PhoenixmlDb.Xslt.Tests;

/// <summary>
/// A node that a transformation returns is the caller's node only when the caller's store holds that
/// object (xslt#516). Its id is the inner run's: the caller's store was asked by id, and an id that
/// fell in the run of a freed temporary tree of the caller's read as an error, not as "not mine".
/// </summary>
public class ReanchorForeignNodeTests
{
    private static void Collect()
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
    }

    // An element with one text child, built in the store's main part or in its open temporary tree.
    private static XdmElement BuildElement(XdmInMemoryStore store, string name, string value)
    {
        var elementId = store.NextId();
        var text = new XdmText { Id = store.NextId(), Document = new DocumentId(1), Parent = elementId, Value = value };
        store.Register(text);
        var element = new XdmElement
        {
            Id = elementId,
            Document = new DocumentId(1),
            Parent = NodeId.None,
            LocalName = name,
            Namespace = NamespaceId.None,
            Attributes = [],
            Children = [text.Id],
            NamespaceDeclarations = [],
        };
        store.Register(element);
        return element;
    }

    private static XsltTransformEngine.CrossStoreNodeRef Wrap(string xml, XdmNode node)
        => new(xml, IsElement: true) { RootIsElement = true, Root = node, Node = node };

    // The caller's checks on its result: an element of the caller's store with one text child.
    private static XdmElement CopyIn(XdmInMemoryStore caller, object? result, string name, string value)
    {
        var element = result.Should().BeOfType<XdmElement>().Which;
        element.LocalName.Should().Be(name);
        caller.GetNode(element.Id).Should().BeSameAs(element, "the copy is the caller's node");
        element.Children.Should().ContainSingle();
        caller.GetNode(element.Children[0]).Should().BeOfType<XdmText>().Which.Value.Should().Be(value);
        return element;
    }

    [Fact]
    public void AForeignNodeWhoseIdFallsInACollectedCallerTreeIsCopied()
    {
        var caller = new XdmInMemoryStore();
        var droppedId = BuildTreeAndDrop(caller);
        Collect();
        var other = new XdmInMemoryStore();
        var foreign = BuildElement(other, "a", "t");
        foreign.Id.Should().Be(droppedId, "both stores give the same first ids");

        var result = XsltTransformProvider.ReanchorCrossStoreResult(Wrap("<a>t</a>", foreign), caller);

        CopyIn(caller, result, "a", "t").Should().NotBeSameAs(foreign);
    }

    // A temporary tree of the caller's that nothing refers to when this method returns.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static NodeId BuildTreeAndDrop(XdmInMemoryStore caller)
    {
        using (caller.TemporaryTree())
            return BuildElement(caller, "dropped", "x").Id;
    }

    [Fact]
    public void ANodeOfALiveCallerTreeComesBackAsItself()
    {
        var caller = new XdmInMemoryStore();
        XdmElement held;
        using (caller.TemporaryTree())
            held = BuildElement(caller, "kept", "k");
        held.Store.Should().BeOfType<TemporaryTreeStore>();
        Collect();

        var result = XsltTransformProvider.ReanchorCrossStoreResult(Wrap("<kept>k</kept>", held), caller);

        result.Should().BeSameAs(held);
    }

    [Fact]
    public void AForeignNodeWhoseIdFallsInALiveCallerTreeIsCopied()
    {
        var caller = new XdmInMemoryStore();
        XdmElement callers;
        using (caller.TemporaryTree())
            callers = BuildElement(caller, "mine", "m");
        Collect();
        var other = new XdmInMemoryStore();
        var foreign = BuildElement(other, "b", "u");
        foreign.Id.Should().Be(callers.Id, "both stores give the same first ids");

        var result = XsltTransformProvider.ReanchorCrossStoreResult(Wrap("<b>u</b>", foreign), caller);

        var copy = CopyIn(caller, result, "b", "u");
        copy.Should().NotBeSameAs(foreign);
        copy.Should().NotBeSameAs(callers);
        caller.GetNode(callers.Id).Should().BeSameAs(callers, "the caller's own node is unchanged");
    }
}
