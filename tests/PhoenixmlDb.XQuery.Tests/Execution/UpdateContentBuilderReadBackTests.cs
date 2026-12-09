using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The content of an insert or replace is copied into the query's node builder and read back from
/// it. A builder that does not return the node it registered (a host's <see cref="INodeBuilder"/>)
/// is refused: the original node was listed in place of the copy, and placed itself.
/// </summary>
public class UpdateContentBuilderReadBackTests
{
    [Fact]
    public void A_builder_that_does_not_return_the_copy_is_refused_and_nothing_is_listed()
    {
        var other = new XdmDocumentStore();
        var document = other.LoadFromString("<x/>");
        var x = (XdmElement)other.GetNode(document.DocumentElement!.Value)!;
        var builder = new BuilderThatReturnsNothing();
        var engine = new QueryEngine(nodeProvider: builder);
        using var context = engine.CreateContext();
        var items = new List<object?> { x };

        var act = () => context.CopyUpdateContent(items, builder);

        act.Should().Throw<InvalidOperationException>().WithMessage("*did not return the node*");
        items.Should().ContainSingle().Which.Should().BeSameAs(x);
        context.PendingUpdates.HasUpdates.Should().BeFalse();
    }

    private sealed class BuilderThatReturnsNothing : INodeBuilder
    {
        private ulong _lastId;
        private uint _lastNamespace;

        public XdmNode? GetNode(NodeId nodeId) => null;

        public string? GetNamespaceUri(NamespaceId id) => null;

        public IEnumerable<XdmAttribute> GetAttributes(XdmElement element) => [];

        public NodeId AllocateId() => new(++_lastId);

        public void RegisterNode(XdmNode node)
        {
        }

        public NamespaceId InternNamespace(string uri) => new(++_lastNamespace);
    }
}
