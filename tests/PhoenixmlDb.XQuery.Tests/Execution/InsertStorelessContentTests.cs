using System.Text;
using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// A host applies its own update list to a stored document, with content it made that has no
/// store. That content's attributes and descendants are read in the target store: one the store
/// does not have is FODC0002 before anything changes, and the nodes it does have are copied as new
/// nodes. The inserted element was registered with its child missing and no error, or the stored
/// document was changed before a later step failed.
/// </summary>
public class InsertStorelessContentTests
{
    private const string Uri = "urn:test:storeless";

    private static (XdmDocumentStore Store, XdmElement Root) Stored()
    {
        var store = new XdmDocumentStore();
        var doc = store.LoadFromString("<r><a>y</a></r>", Uri);
        return (store, (XdmElement)store.GetNode(doc.DocumentElement!.Value)!);
    }

    private static XdmElement Storeless(bool withResolver, params NodeId[] children) => new()
    {
        Id = new NodeId(90_100), Document = new DocumentId(0), Namespace = NamespaceId.None, LocalName = "n",
        Attributes = [], Children = children, NamespaceDeclarations = [],
        StringValueResolver = withResolver ? static _ => "x" : null,
    };

    /// <summary>The tree under <paramref name="id"/> in <paramref name="store"/>, as text.</summary>
    private static string Tree(XdmDocumentStore store, NodeId id)
    {
        var sb = new StringBuilder();
        void Walk(NodeId n)
        {
            switch (store.GetNode(n))
            {
                case XdmElement e:
                    sb.Append('<').Append(e.LocalName).Append('>');
                    foreach (var c in e.Children) Walk(c);
                    sb.Append("</").Append(e.LocalName).Append('>');
                    break;
                case XdmText t:
                    sb.Append(t.Value);
                    break;
                case null:
                    sb.Append("[missing ").Append(n.Value).Append(']');
                    break;
            }
        }
        Walk(id);
        return sb.ToString();
    }

    private static string Apply(XdmDocumentStore store, XdmElement target, XdmNode content)
    {
        var pul = new PendingUpdateList();
        pul.AddInsert(target, content, InsertPosition.AsLastInto);
        try
        {
            PendingUpdateApplicator.Apply(pul, store);
            return "applied";
        }
#pragma warning disable CA1031 // the test reports any error by its code
        catch (Exception e)
#pragma warning restore CA1031
        {
            return e is XQueryRuntimeException q ? "error " + q.ErrorCode : "error " + e.GetType().Name;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_child_no_store_has_is_FODC0002_and_nothing_changes(bool withResolver)
    {
        var (store, r) = Stored();
        var before = Tree(store, r.Id);
        var outcome = Apply(store, r, Storeless(withResolver, new NodeId(90_101)));
        (outcome + " | " + Tree(store, r.Id)).Should().Be("error FODC0002 | " + before);
    }

    [Fact]
    public void A_missing_grandchild_is_FODC0002_and_nothing_changes()
    {
        var (store, r) = Stored();
        // An element of the store whose child id the store does not have.
        var m = new XdmElement
        {
            Id = ((INodeBuilder)store).AllocateId(), Document = new DocumentId(0), Namespace = NamespaceId.None, LocalName = "m",
            Attributes = [], Children = [new NodeId(90_201)], NamespaceDeclarations = [],
        };
        store.RegisterNode(m);
        var before = Tree(store, r.Id);
        var outcome = Apply(store, r, Storeless(withResolver: true, m.Id));
        (outcome + " | " + Tree(store, r.Id)).Should().Be("error FODC0002 | " + before);
    }

    // Children the store holds are copied: new nodes under the new element; the originals keep their parent.
    [Fact]
    public void Children_the_store_holds_are_copied_as_new_nodes()
    {
        var (store, r) = Stored();
        var a = (XdmElement)store.GetNode(r.Children[0])!;
        var y = store.GetNode(a.Children[0])!;
        var outcome = Apply(store, r, Storeless(withResolver: false, y.Id));

        outcome.Should().Be("applied");
        Tree(store, r.Id).Should().Be("<r><a>y</a><n>y</n></r>");
        var updated = (XdmElement)store.GetNode(r.Id)!;
        var n = (XdmElement)store.GetNode(updated.Children[^1])!;
        n.StringValue.Should().Be("y");
        var copy = store.GetNode(n.Children[0])!;
        copy.Id.Should().NotBe(y.Id);
        copy.Parent.Should().Be(n.Id);
        store.GetNode(y.Id)!.Parent.Should().Be(a.Id);
    }

    // An attribute the store holds is copied with the element: same name, namespace and value; the original keeps its parent.
    [Fact]
    public void Attributes_the_store_holds_are_copied_with_the_element()
    {
        var store = new XdmDocumentStore();
        var doc = store.LoadFromString("<r xmlns:p='urn:p'><a p:k='1'>y</a></r>", Uri);
        var r = (XdmElement)store.GetNode(doc.DocumentElement!.Value)!;
        var a = (XdmElement)store.GetNode(r.Children[0])!;
        var k = (XdmAttribute)store.GetNode(a.Attributes[0])!;
        var y = store.GetNode(a.Children[0])!;
        var n = Storeless(withResolver: false, y.Id);
        n = new XdmElement
        {
            Id = n.Id, Document = n.Document, Namespace = n.Namespace, LocalName = n.LocalName,
            Attributes = [k.Id], Children = n.Children, NamespaceDeclarations = [],
        };

        Apply(store, r, n).Should().Be("applied");
        var updated = (XdmElement)store.GetNode(r.Id)!;
        var copy = (XdmElement)store.GetNode(updated.Children[^1])!;
        var copied = (XdmAttribute)store.GetNode(copy.Attributes.Single())!;
        (copied.LocalName, copied.Value, ((IXdmNodeStore)store).GetNamespaceUri(copied.Namespace)).Should().Be(("k", "1", "urn:p"));
        copied.Id.Should().NotBe(k.Id);
        copied.Parent.Should().Be(copy.Id);
        store.GetNode(k.Id)!.Parent.Should().Be(a.Id);
    }

    // An ordinary query insert into a stored document is unchanged.
    [Fact]
    public async Task A_query_insert_into_a_stored_document_is_as_before()
    {
        var (store, r) = Stored();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile($"insert node <n>x</n> into doc('{Uri}')/r");
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        await foreach (var _ in compiled.ExecutionPlan!.ExecuteAsync(engine.CreateContext())) { }
        Tree(store, r.Id).Should().Be("<r><a>y</a><n>x</n></r>");
    }
}
