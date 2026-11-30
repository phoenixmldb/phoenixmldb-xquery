using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// A host may give the query no store that builds nodes, and bind a node of an
/// <see cref="XdmDocumentStore"/> as an external variable. The content of an insert or replace
/// expression is then copied into a store of its own when the expression is evaluated. A node of
/// the target's store was placed itself: one node was in two places.
/// </summary>
public class UpdateContentWithoutQueryStoreTests
{
    private const string Doc = "urn:test:a";

    private static (XdmDocumentStore Store, XdmElement Root) Setup()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<r><a k='1'><x/></a><b/></r>", Doc);
        return (store, (XdmElement)store.GetNode(store.ResolveDocument(Doc)!.DocumentElement!.Value)!);
    }

    // The query has no node store: its variables are the host's nodes.
    private static async Task<QueryExecutionContext> RunAsync(string update, XdmElement root, XdmNode? other = null, bool deferred = false)
    {
        var engine = new QueryEngine();
        var compiled = engine.Compile("declare variable $n external; " + (other is null ? "" : "declare variable $f external; ") + update);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var context = engine.CreateContext();
        context.DeferPendingUpdates = deferred;
        context.SetExternalVariable("n", root);
        if (other is not null)
            context.SetExternalVariable("f", other);
        await foreach (var _ in compiled.ExecutionPlan!.ExecuteAsync(context)) { }
        return context;
    }

    private static async Task<string> TextAsync(XdmDocumentStore store, string expression)
    {
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile($"let $r := doc('{Doc}')/r return string-join(({expression}) ! string(.), '|')");
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<object?>();
        await foreach (var item in engine.ExecuteAsync(compiled.ExecutionPlan!))
            items.Add(item);
        return string.Concat(items.Select(i => i?.ToString()));
    }

    [Theory]
    [InlineData("insert node $n/a into $n/b",
        "serialize($r), $r/a is $r/b/a, $r/a/x is $r/b/a/x, name($r/a/..)",
        "<r><a k=\"1\"><x/></a><b><a k=\"1\"><x/></a></b></r>|false|false|r")]
    [InlineData("insert node $n/a after $n/b",
        "serialize($r), $r/a[1] is $r/a[2], $r/a[1]/x is $r/a[2]/x",
        "<r><a k=\"1\"><x/></a><b/><a k=\"1\"><x/></a></r>|false|false")]
    [InlineData("replace node $n/b with $n/a",
        "serialize($r), $r/a[1] is $r/a[2], $r/a[1]/x is $r/a[2]/x",
        "<r><a k=\"1\"><x/></a><a k=\"1\"><x/></a></r>|false|false")]
    // The copy is made when the expression is evaluated
    [InlineData("(insert node $n/a into $n/b, replace value of node $n/a/@k with '2')",
        "serialize($r)",
        "<r><a k=\"2\"><x/></a><b><a k=\"1\"><x/></a></b></r>")]
    [InlineData("insert node $n/a/@k into $n/b",
        "serialize($r), $r/a/@k is $r/b/@k, name($r/a/@k/..)",
        "<r><a k=\"1\"><x/></a><b k=\"1\"/></r>|false|a")]
    public async Task Content_of_the_target_s_store_is_copied(string update, string check, string expected)
    {
        var (store, root) = Setup();
        using var context = await RunAsync(update, root);
        (await TextAsync(store, check)).Should().Be(expected);
    }

    [Fact]
    public async Task Content_of_another_store_is_copied_with_its_namespaces()
    {
        var (store, root) = Setup();
        var otherStore = new XdmDocumentStore();
        var document = otherStore.LoadFromString("<f xmlns:p='urn:p' p:k='1'><p:g/></f>");
        var other = otherStore.GetNode(document.DocumentElement!.Value)!;

        using var context = await RunAsync("insert node $f into $n/b", root, other);

        (await TextAsync(store, "namespace-uri($r/b/f/@*), $r/b/f/@*, namespace-uri($r/b/f/*), local-name($r/b/f/*)")).Should().Be("urn:p|1|urn:p|g");
        other.Store.Should().BeSameAs(otherStore);
        other.Parent.Should().Be(document.Id);
    }

    [Fact]
    public async Task Nothing_is_made_in_the_target_s_store_before_the_update_is_applied()
    {
        var (store, root) = Setup();
        var count = store.NodeCount;

        using var context = await RunAsync("insert node ('t', $n/a) into $n/b", root, deferred: true);

        context.PendingUpdates.HasUpdates.Should().BeTrue();
        store.NodeCount.Should().Be(count);
        (await TextAsync(store, "serialize($r)")).Should().Be("<r><a k=\"1\"><x/></a><b/></r>");
        PendingUpdateApplicator.ApplyUpdates(context.PendingUpdates, context);
        (await TextAsync(store, "serialize($r)")).Should().Be("<r><a k=\"1\"><x/></a><b>t<a k=\"1\"><x/></a></b></r>");
    }

    [Fact]
    public async Task A_child_that_the_content_s_store_does_not_have_is_FODC0002_and_nothing_is_changed()
    {
        var (store, root) = Setup();
        var count = store.NodeCount;
        var other = new XdmElement
        {
            Id = new NodeId(1), Document = new DocumentId(9), Namespace = NamespaceId.None, LocalName = "f",
            Attributes = XdmElement.EmptyAttributes, Children = [new NodeId(2)],
            NamespaceDeclarations = XdmElement.EmptyNamespaceDeclarations, StringValueResolver = _ => "",
        };
        other.AttachStore(new EmptyStore());

        var act = () => RunAsync("insert node $f into $n/b", root, other);

        (await act.Should().ThrowAsync<XQueryRuntimeException>()).Which.ErrorCode.Should().Be("FODC0002");
        store.NodeCount.Should().Be(count);
        (await TextAsync(store, "serialize($r)")).Should().Be("<r><a k=\"1\"><x/></a><b/></r>");
    }

    [Fact]
    public async Task A_copied_attribute_keeps_IsIdRef()
    {
        var (store, root) = Setup();
        var a = (XdmElement)store.GetNode(root.Children[0])!;
        var k = (XdmAttribute)store.GetNode(a.Attributes[0])!;
        store.RegisterNode(new XdmAttribute
        {
            Id = k.Id, Document = k.Document, Namespace = k.Namespace, LocalName = k.LocalName, Prefix = k.Prefix,
            Value = k.Value, IsIdRef = true, Parent = k.Parent,
        });

        using var context = await RunAsync("insert node $n/a/@k into $n/b", root);

        var b = (XdmElement)store.GetNode(root.Children[1])!;
        var copy = (XdmAttribute)store.GetNode(b.Attributes.Should().ContainSingle().Which)!;
        copy.Id.Should().NotBe(k.Id);
        copy.IsIdRef.Should().BeTrue();
    }

    private sealed class EmptyStore : IXdmNodeStore
    {
        public XdmNode? GetNode(NodeId id) => null;

        public string? GetNamespaceUri(NamespaceId id) => null;

        public bool TryGetNamespaceId(string uri, out NamespaceId id)
        {
            id = NamespaceId.None;
            return false;
        }
    }
}
