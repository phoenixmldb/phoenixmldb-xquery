using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;
using PhoenixmlDb.XQuery.Functions;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// Update lists that a host builds or applies itself, on a store with a document marked read-only
/// (<see cref="XdmDocumentStore.MarkReadOnly"/>): a target is found by its id in the store, so a node
/// object that carries the id of a read-only node is refused (phx:XUDY9001) wherever its own parent
/// points; the parents of the targets are read once, before the first change; and the content of an
/// insert or a replace is a copy when the node the store holds under its id is not free.
/// </summary>
public sealed class ReadOnlyDocumentHostListTests
{
    private const string Ro = "urn:test:ro";
    private const string Wr = "urn:test:w";
    private const string Un = "urn:test:u";
    private const string Refused = "a target with the id of a node of a read-only document is refused";
    private const string Copied = "the content of a host list is a copy when its node is not free";
    private const string Kept = "a list on documents that are not read-only gives the result it gave before";

    private sealed record Setup(XdmDocumentStore Store, QueryEngine Engine);

    private static Setup Make(bool mark = true)
    {
        var store = new XdmDocumentStore();
        var ro = store.LoadFromString("<r><a k='1'>t<!--c--><?p x?></a><b/></r>", Ro);
        store.LoadFromString("<w><x/></w>", Wr);
        store.LoadFromString("<r><a k='1'>t</a><b/></r>", Un);
        if (mark)
            store.MarkReadOnly(ro);
        return new Setup(store, new QueryEngine(nodeProvider: store, documentResolver: store));
    }

    private static async Task<List<object?>> ItemsAsync(QueryEngine engine, string query, QueryExecutionContext? context = null)
    {
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<object?>();
        var run = context ?? engine.CreateContext();
        try
        {
            await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(run))
                items.Add(item);
        }
        finally
        {
            if (context is null)
                run.Dispose();
        }
        return items;
    }

    private static async Task<XdmNode> NodeAsync(QueryEngine engine, string query)
        => (XdmNode)(await ItemsAsync(engine, query))[0]!;

    private static async Task<string> TextAsync(QueryEngine engine, string uri)
        => (string)(await ItemsAsync(engine, $"serialize(doc('{uri}'))"))[0]!;

    // A node object with the id of `original` and the parent `parent`, made by the host and attached to the store.
    private static XdmNode Forged(XdmNode original, NodeId? parent, XdmDocumentStore store)
    {
        XdmNode node = original switch
        {
            XdmElement e => new XdmElement
            {
                Id = e.Id, Document = e.Document, Namespace = e.Namespace, LocalName = e.LocalName, Prefix = e.Prefix,
                Attributes = e.Attributes, Children = e.Children, NamespaceDeclarations = e.NamespaceDeclarations,
                StringValueResolver = _ => "",
            },
            XdmAttribute a => new XdmAttribute
            {
                Id = a.Id, Document = a.Document, Namespace = a.Namespace, LocalName = a.LocalName, Value = a.Value,
            },
            XdmText t => new XdmText { Id = t.Id, Document = t.Document, Value = t.Value },
            XdmComment c => new XdmComment { Id = c.Id, Document = c.Document, Value = c.Value },
            XdmProcessingInstruction p => new XdmProcessingInstruction { Id = p.Id, Document = p.Document, Target = p.Target, Value = p.Value },
            _ => throw new ArgumentException(original.GetType().Name, nameof(original)),
        };
        node.Parent = parent;
        node.AttachStore(store);
        return node;
    }

    private static readonly Dictionary<string, string> KindPaths = new()
    {
        ["element"] = "/r/a",
        ["attribute"] = "/r/a/@k",
        ["text"] = "/r/a/text()",
        ["comment"] = "/r/a/comment()",
        ["pi"] = "/r/a/processing-instruction()",
    };

    // The operations XQUF allows on each kind of target.
    private static readonly (string Op, string[] Kinds)[] Operations =
    [
        ("insert-into", ["element"]),
        ("insert-before", ["element", "text", "comment", "pi"]),
        ("insert-after", ["element", "text", "comment", "pi"]),
        ("delete", ["element", "attribute", "text", "comment", "pi"]),
        ("replace-node", ["element", "attribute", "text", "comment", "pi"]),
        ("replace-value", ["element", "attribute", "text", "comment", "pi"]),
        ("rename", ["element", "attribute", "pi"]),
    ];

    public static TheoryData<string, string, string> Matrix()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var parent in new[] { "none", "other-document" })
        {
            foreach (var (op, kinds) in Operations)
            {
                foreach (var kind in kinds)
                    data.Add(kind, parent, op);
            }
        }
        return data;
    }

    private static async Task<PendingUpdateList> ListAsync(Setup s, string op, XdmNode target)
    {
        var pul = new PendingUpdateList();
        switch (op)
        {
            case "insert-into": pul.AddInsert(target, await NodeAsync(s.Engine, "<n/>"), InsertPosition.Into); break;
            case "insert-before": pul.AddInsert(target, await NodeAsync(s.Engine, "<n/>"), InsertPosition.Before); break;
            case "insert-after": pul.AddInsert(target, await NodeAsync(s.Engine, "<n/>"), InsertPosition.After); break;
            case "delete": pul.AddDelete(target); break;
            case "replace-node":
                pul.AddReplaceNode(target, target is XdmAttribute
                    ? await NodeAsync(s.Engine, "attribute q { '2' }")
                    : await NodeAsync(s.Engine, "<n/>"));
                break;
            case "replace-value": pul.AddReplaceValue(target, "v"); break;
            case "rename": pul.AddRename(target, new QName(NamespaceId.None, "z")); break;
        }
        return pul;
    }

    [Theory]
    [MemberData(nameof(Matrix))]
    public async Task A_node_with_the_id_of_a_read_only_node_is_refused(string kind, string parent, string op)
    {
        var s = Make();
        var original = await NodeAsync(s.Engine, $"doc('{Ro}'){KindPaths[kind]}");
        var x = await NodeAsync(s.Engine, $"doc('{Wr}')/w/x");
        var ro = await TextAsync(s.Engine, Ro);
        var w = await TextAsync(s.Engine, Wr);
        var target = Forged(original, parent == "none" ? null : x.Id, s.Store);
        var pul = await ListAsync(s, op, target);
        using var context = s.Engine.CreateContext();

        var act = () => PendingUpdateApplicator.ApplyUpdates(pul, context);

        act.Should().Throw<XQueryRuntimeException>(Refused).Which.ErrorCode.Should().Be("XUDY9001", Refused);
        (await TextAsync(s.Engine, Ro)).Should().Be(ro, Refused);
        (await TextAsync(s.Engine, Wr)).Should().Be(w, Refused);
    }

    // ---- The parents are read once, before the first change ----

    [Fact]
    public async Task An_attached_node_inserted_elsewhere_and_deleted_in_one_list_leaves_its_copy()
    {
        var s = Make(mark: false);
        var a = await NodeAsync(s.Engine, $"doc('{Un}')/r/a");
        var x = await NodeAsync(s.Engine, $"doc('{Wr}')/w/x");
        var pul = new PendingUpdateList();
        pul.AddInsert(x, a, InsertPosition.Into);
        pul.AddDelete(a);
        using var context = s.Engine.CreateContext();

        PendingUpdateApplicator.ApplyUpdates(pul, context);

        (await TextAsync(s.Engine, Un)).Should().Be("<r><b/></r>", Copied);
        (await TextAsync(s.Engine, Wr)).Should().Be("<w><x><a k=\"1\">t</a></x></w>", Copied);
    }

    public static TheoryData<string> TwoUpdatesOfOneNode => new() { "delete+replace", "rename+delete" };

    [Theory]
    [MemberData(nameof(TwoUpdatesOfOneNode))]
    public async Task Two_updates_of_one_node_give_the_result_they_gave_before(string list)
    {
        var s = Make(mark: false);
        var a = await NodeAsync(s.Engine, $"doc('{Un}')/r/a");
        var pul = new PendingUpdateList();
        if (list == "delete+replace")
        {
            pul.AddDelete(a);
            pul.AddReplaceNode(a, await NodeAsync(s.Engine, "<y/>"));
        }
        else
        {
            pul.AddRename(a, new QName(NamespaceId.None, "z"));
            pul.AddDelete(a);
        }
        using var context = s.Engine.CreateContext();

        PendingUpdateApplicator.ApplyUpdates(pul, context);

        (await TextAsync(s.Engine, Un)).Should().Be(list == "delete+replace" ? "<r><y/><b/></r>" : "<r><b/></r>", Kept);
    }

    // ---- Content ----

    [Fact]
    public async Task A_read_only_node_in_the_content_of_a_host_list_is_copied()
    {
        var s = Make();
        var a = await NodeAsync(s.Engine, $"doc('{Ro}')/r/a");
        var r = await NodeAsync(s.Engine, $"doc('{Ro}')/r");
        var x = await NodeAsync(s.Engine, $"doc('{Wr}')/w/x");
        var ro = await TextAsync(s.Engine, Ro);
        var pul = new PendingUpdateList();
        pul.AddInsert(x, a, InsertPosition.Into);
        using var context = s.Engine.CreateContext();

        PendingUpdateApplicator.ApplyUpdates(pul, context);

        (await TextAsync(s.Engine, Ro)).Should().Be(ro, Copied);
        s.Store.GetNode(a.Id)!.Parent.Should().Be(r.Id, Copied);
        var inserted = await NodeAsync(s.Engine, $"doc('{Wr}')/w/x/a");
        inserted.Id.Should().NotBe(a.Id, Copied);
        (await TextAsync(s.Engine, Wr)).Should().Be("<w><x><a k=\"1\">t<!--c--><?p x?></a></x></w>", Copied);
    }

    [Fact]
    public async Task A_host_leaf_with_the_id_of_a_read_only_node_is_copied()
    {
        var s = Make();
        var t = await NodeAsync(s.Engine, $"doc('{Ro}')/r/a/text()");
        var x = await NodeAsync(s.Engine, $"doc('{Wr}')/w/x");
        var ro = await TextAsync(s.Engine, Ro);
        var leaf = new XdmText { Id = t.Id, Document = t.Document, Value = "host" };
        var pul = new PendingUpdateList();
        pul.AddInsert(x, leaf, InsertPosition.Into);
        using var context = s.Engine.CreateContext();

        PendingUpdateApplicator.ApplyUpdates(pul, context);

        (await TextAsync(s.Engine, Ro)).Should().Be(ro, Copied);
        (await TextAsync(s.Engine, Wr)).Should().Be("<w><x>host</x></w>", Copied);
    }

    [Fact]
    public async Task A_free_node_used_once_is_linked_as_it_is()
    {
        var s = Make(mark: false);
        var x = await NodeAsync(s.Engine, $"doc('{Wr}')/w/x");
        var n = await NodeAsync(s.Engine, "<n/>");
        var pul = new PendingUpdateList();
        pul.AddInsert(x, n, InsertPosition.Into);
        using var context = s.Engine.CreateContext();

        PendingUpdateApplicator.ApplyUpdates(pul, context);

        (await NodeAsync(s.Engine, $"doc('{Wr}')/w/x/n")).Id.Should().Be(n.Id, Kept);
    }

    [Fact]
    public async Task A_node_used_twice_in_one_list_is_copied_the_second_time()
    {
        var s = Make(mark: false);
        var w = await NodeAsync(s.Engine, $"doc('{Wr}')/w");
        var x = await NodeAsync(s.Engine, $"doc('{Wr}')/w/x");
        var n = await NodeAsync(s.Engine, "<n/>");
        var pul = new PendingUpdateList();
        pul.AddInsert(x, n, InsertPosition.Into);
        pul.AddInsert(w, n, InsertPosition.Into);
        using var context = s.Engine.CreateContext();

        PendingUpdateApplicator.ApplyUpdates(pul, context);

        (await TextAsync(s.Engine, Wr)).Should().Be("<w><x><n/></x><n/></w>", Copied);
        // Two steps, so a node listed in both places is read twice (a path removes duplicate nodes).
        var ids = (await ItemsAsync(s.Engine, $"(doc('{Wr}')/w/x/n, doc('{Wr}')/w/n)")).Cast<XdmNode>().Select(i => i.Id).ToList();
        ids.Should().HaveCount(2, Copied);
        ids.Should().OnlyHaveUniqueItems(Copied);
    }

    // ---- The public Apply ----

    [Fact]
    public async Task Apply_on_a_read_only_target_is_refused()
    {
        var s = Make();
        var a = await NodeAsync(s.Engine, $"doc('{Ro}')/r/a");
        var ro = await TextAsync(s.Engine, Ro);
        var pul = new PendingUpdateList();
        pul.AddDelete(a);

        var act = () => PendingUpdateApplicator.Apply(pul, s.Store);

        act.Should().Throw<XQueryRuntimeException>(Refused).Which.ErrorCode.Should().Be("XUDY9001", Refused);
        (await TextAsync(s.Engine, Ro)).Should().Be(ro, Refused);
    }

    [Fact]
    public async Task Apply_on_a_document_that_is_not_marked_applies_the_list()
    {
        var s = Make();
        var x = await NodeAsync(s.Engine, $"doc('{Wr}')/w/x");
        var pul = new PendingUpdateList();
        pul.AddRename(x, new QName(NamespaceId.None, "z"));

        PendingUpdateApplicator.Apply(pul, s.Store).Should().Be(1, Kept);
        (await TextAsync(s.Engine, Wr)).Should().Be("<w><z/></w>", Kept);
    }

    // ---- Queries alone ----

    /// <summary>A host function that returns the read-only element a.</summary>
    private sealed class HostNode(XdmNode node) : XQueryFunction
    {
        public override QName Name => new(new NamespaceId(9001), "ro");
        public override XdmSequenceType ReturnType => XdmSequenceType.ZeroOrMoreItems;
        public override IReadOnlyList<FunctionParameterDef> Parameters => [];
        public override ValueTask<object?> InvokeAsync(IReadOnlyList<object?> arguments, PhoenixmlDb.XQuery.Ast.ExecutionContext context)
            => ValueTask.FromResult<object?>(node);
    }

    public static TheoryData<string> QueryUpdates => new()
    {
        "delete node {n}",
        "replace value of node {n} with 'v'",
        "rename node {n} as 'z'",
    };

    [Theory]
    [MemberData(nameof(QueryUpdates))]
    public async Task A_read_only_node_from_a_host_function_is_refused(string update)
    {
        var s0 = Make();
        var a = await NodeAsync(s0.Engine, $"doc('{Ro}')/r/a");
        var functions = FunctionLibrary.Standard.Copy();
        functions.RegisterNamespaceUri("urn:test:host", new NamespaceId(9001));
        functions.Register(new HostNode(a));
        var engine = new QueryEngine(functions: functions, nodeProvider: s0.Store, documentResolver: s0.Store);
        var ro = await TextAsync(engine, Ro);

        var act = () => ItemsAsync(engine, update.Replace("{n}", "Q{urn:test:host}ro()", StringComparison.Ordinal));

        (await act.Should().ThrowAsync<XQueryRuntimeException>(Refused)).Which.ErrorCode.Should().Be("XUDY9001", Refused);
        (await TextAsync(engine, Ro)).Should().Be(ro, Refused);
    }

    [Theory]
    [MemberData(nameof(QueryUpdates))]
    public async Task A_read_only_node_from_another_query_in_an_external_variable_is_refused(string update)
    {
        var s = Make();
        var a = await NodeAsync(s.Engine, $"doc('{Ro}')/r/a");
        var ro = await TextAsync(s.Engine, Ro);
        using var context = s.Engine.CreateContext();
        context.SetExternalVariable("n", a);

        XQueryRuntimeException? error = null;
        try
        {
            await ItemsAsync(s.Engine, "declare variable $n external; " + update.Replace("{n}", "$n", StringComparison.Ordinal), context);
        }
        catch (XQueryRuntimeException e)
        {
            error = e;
        }

        error.Should().NotBeNull(Refused);
        error!.ErrorCode.Should().Be("XUDY9001", Refused);
        (await TextAsync(s.Engine, Ro)).Should().Be(ro, Refused);
    }

    // ---- An earlier document-node object ----

    [Fact]
    public async Task An_earlier_object_of_a_read_only_document_node_is_refused()
    {
        var s = Make(mark: false);
        var old = (XdmDocument)await NodeAsync(s.Engine, $"doc('{Ro}')");
        await ItemsAsync(s.Engine, $"insert node comment {{ 'first' }} as first into doc('{Ro}')");
        var current = (XdmDocument)s.Store.GetNode(old.Id)!;
        current.Should().NotBeSameAs(old, "a change of its children replaces the document node object");
        s.Store.MarkReadOnly(current);
        var ro = await TextAsync(s.Engine, Ro);
        var pul = new PendingUpdateList();
        pul.AddInsert(old, await NodeAsync(s.Engine, "comment { 'late' }"), InsertPosition.AsLastInto);
        using var context = s.Engine.CreateContext();

        var act = () => PendingUpdateApplicator.ApplyUpdates(pul, context);

        act.Should().Throw<XQueryRuntimeException>(Refused).Which.ErrorCode.Should().Be("XUDY9001", Refused);
        (await TextAsync(s.Engine, Ro)).Should().Be(ro, Refused);
    }

    [Fact]
    public async Task A_deferred_list_applied_after_a_replacement_and_the_mark_is_refused()
    {
        var s = Make(mark: false);
        using var deferred = s.Engine.CreateContext();
        deferred.DeferPendingUpdates = true;
        await ItemsAsync(s.Engine, $"insert node comment {{ 'late' }} as last into doc('{Ro}')", deferred);
        deferred.PendingUpdates.Primitives.Should().ContainSingle();
        await ItemsAsync(s.Engine, $"insert node comment {{ 'first' }} as first into doc('{Ro}')");
        var ro = (XdmDocument)await NodeAsync(s.Engine, $"doc('{Ro}')");
        s.Store.MarkReadOnly(ro);
        var before = await TextAsync(s.Engine, Ro);

        var act = () => PendingUpdateApplicator.ApplyUpdates(deferred.PendingUpdates, deferred);

        act.Should().Throw<XQueryRuntimeException>(Refused).Which.ErrorCode.Should().Be("XUDY9001", Refused);
        (await TextAsync(s.Engine, Ro)).Should().Be(before, Refused);
    }
}
