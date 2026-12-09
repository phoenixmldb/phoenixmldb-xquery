using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests;

/// <summary>
/// The parent of an update target is the node that lists it among its children, also when a host built the
/// tree without setting <see cref="XdmNode.Parent"/> (<see cref="InMemoryUpdatableNodeStore.AddNode"/>). Then an
/// insert before or after and a replace node were dropped with no error (an applied list) or refused as
/// XUDY0029 / XUDY0009 (a query), a query delete changed nothing, and a delete of an applied list removed the
/// node while its parent still listed it. A node that no node lists has no parent: a delete of it changes
/// nothing on both routes (it was removed from the store by an applied list), and a node that two nodes list
/// is phx:XUDY9002 with nothing changed. The parent of an attribute is the element whose attributes list it: a
/// query delete of a host-built attribute k of r (Parent not set) changed nothing, and a query replace of it was
/// XUDY0009. (An applied delete of it removed it before, as now.)
/// fn:analyze-string returns a new element: its parse document no longer lists it, so an update finds no parent
/// for it (XUDY0029 for an insert before it; a delete of it changes nothing).
/// </summary>
/// <remarks>
/// The tree: document D, element r (Parent D), children a and b; b has one text child 't'. "set": a, b and the
/// text have Parent set; "unset": they do not, and r still lists them. Result: "r=[children of r] r@=[attributes
/// of r] b=[children of b] a-held=&lt;a in the store&gt;", after CODE=&lt;code&gt; when the update raised one.
/// </remarks>
public class UpdateTargetParentTests
{
    private const ulong D = 1_000_000_001, R = 1_000_000_002, A = 1_000_000_003, B = 1_000_000_004, T = 1_000_000_005,
        X = 1_000_000_006, P = 1_000_000_007, PT = 1_000_000_008, K = 1_000_000_009;

    private static XdmElement El(ulong id, string name, NodeId[] children, ulong doc = 42, NodeId[]? attributes = null) => new()
    {
        Id = new NodeId(id), Document = new DocumentId(doc), Namespace = NamespaceId.None, LocalName = name,
        Attributes = attributes ?? [], Children = children, NamespaceDeclarations = [],
    };

    /// <summary>
    /// The tree; with <paramref name="twoParents"/>, b lists a after its text as well as r; with <paramref name="attribute"/>,
    /// r has attribute k="1" (Parent r in "set" only).
    /// </summary>
    private static (InMemoryUpdatableNodeStore Store, XdmElement A, XdmText T, XdmAttribute K) Tree(bool parentSet, bool twoParents = false, bool attribute = false)
    {
        var store = new InMemoryUpdatableNodeStore(2_000_000_000);
        var d = new XdmDocument
        {
            Id = new NodeId(D), Document = new DocumentId(42), Children = [new NodeId(R)], DocumentElement = new NodeId(R),
            DocumentElementLocalName = "r",
        };
        var r = El(R, "r", [new NodeId(A), new NodeId(B)], attributes: attribute ? [new NodeId(K)] : null);
        var k = new XdmAttribute { Id = new NodeId(K), Document = new DocumentId(42), Namespace = NamespaceId.None, LocalName = "k", Value = "1" };
        var a = El(A, "a", []);
        var b = El(B, "b", twoParents ? [new NodeId(T), new NodeId(A)] : [new NodeId(T)]);
        var t = new XdmText { Id = new NodeId(T), Document = new DocumentId(42), Value = "t" };
        r.Parent = d.Id;
        if (parentSet)
        {
            a.Parent = r.Id;
            b.Parent = r.Id;
            t.Parent = b.Id;
            k.Parent = r.Id;
        }
        foreach (var n in new XdmNode[] { d, r, a, b, t })
            store.AddNode(n);
        if (attribute)
            store.AddNode(k);
        return (store, a, t, k);
    }

    private static string Name(IUpdatableNodeStore s, NodeId id) => s.GetNode(id) switch
    {
        XdmElement e => e.LocalName,
        XdmText t => "'" + t.Value + "'",
        null => "MISSING#" + id.Value,
        var n => n.NodeKind.ToString(),
    };

    private static string Children(IUpdatableNodeStore s, ulong id) => string.Join(" ", s.GetChildren(new NodeId(id)).Select(c => Name(s, c)));

    private static string State(InMemoryUpdatableNodeStore s)
    {
        var r = s.GetNode(new NodeId(R)) as XdmElement;
        var attrs = r is null ? "?" : string.Join(" ", s.GetAttributes(r).Select(x => x.LocalName + "=" + x.Value));
        return $"r=[{Children(s, R)}] r@=[{attrs}] b=[{Children(s, B)}] a-held={s.GetNode(new NodeId(A)) is not null}";
    }

    private static string? CodeOf(Exception e) => e switch
    {
        XQueryRuntimeException r => r.ErrorCode,
        PhoenixmlDb.XQuery.Functions.XQueryException q => q.ErrorCode,
        _ => null,
    };

    private static readonly Dictionary<string, string> Queries = new()
    {
        ["insert-before"] = "insert node <x/> before $a",
        ["insert-after"] = "insert node <x/> after $a",
        ["replace-node"] = "replace node $a with <x/>",
        ["delete"] = "delete node $a",
        ["replace-value-text"] = "replace value of node $t with 'z'",
        ["insert-attribute-after"] = "insert node attribute k {'1'} after $a",
        ["xudy0024-before"] = "insert nodes (attribute {QName('urn:u1', 'p:k')} {'1'}, attribute {QName('urn:u2', 'p:m')} {'2'}) before $a",
        ["delete-attribute"] = "delete node $k",
        ["replace-attribute"] = "replace node $k with attribute k {'2'}",
    };

    private static async Task<string> Capture(Func<Task<string>> run, Func<string> state)
    {
        try
        {
            return await run();
        }
#pragma warning disable CA1031 // a row records any error by its code
        catch (Exception e) when (CodeOf(e) is { } code)
#pragma warning restore CA1031
        {
            return $"CODE={code} " + state();
        }
    }

    private static Task<string> RunQuery(bool parentSet, string op)
    {
        var attribute = op.EndsWith("-attribute", StringComparison.Ordinal);
        var (store, a, t, k) = Tree(parentSet, attribute: attribute);
        return Capture(async () =>
        {
            var engine = new QueryEngine(nodeProvider: store);
            var compiled = engine.Compile("declare variable $a external; declare variable $t external; "
                + (attribute ? "declare variable $k external; " : "") + Queries[op]);
            Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(e => e.Message)));
            using var context = engine.CreateContext();
            context.SetExternalVariable("a", a);
            context.SetExternalVariable("t", t);
            if (attribute)
                context.SetExternalVariable("k", k);
            await foreach (var _ in compiled.ExecutionPlan!.ExecuteAsync(context)) { }
            return State(store);
        }, () => State(store));
    }

    private static Task<string> RunPul(bool parentSet, string op, bool twoParents = false)
    {
        var (store, a, t, k) = Tree(parentSet, twoParents, attribute: op == "delete-attribute");
        var x = El(X, "x", []);
        store.AddNode(x);
        var pul = new PendingUpdateList();
        switch (op)
        {
            case "insert-before": pul.AddInsert(a, x, InsertPosition.Before); break;
            case "insert-after": pul.AddInsert(a, x, InsertPosition.After); break;
            case "replace-node": pul.AddReplaceNode(a, x); break;
            case "delete": pul.AddDelete(a); break;
            case "delete-attribute": pul.AddDelete(k); break;
            default: pul.AddReplaceValue(t, "z"); break;
        }
        return Capture(() =>
        {
            var engine = new QueryEngine(nodeProvider: store);
            using var context = engine.CreateContext();
            PendingUpdateApplicator.ApplyUpdates(pul, context);
            return Task.FromResult(State(store) + $" pul-left={pul.Primitives.Count}");
        }, () => State(store));
    }

    /// <summary>Element p (text 'old') in the store, listed by no node.</summary>
    private static Task<string> RunParentless(string op, bool query)
    {
        var store = new InMemoryUpdatableNodeStore(2_000_000_000);
        var p = El(P, "p", [new NodeId(PT)], doc: 43);
        var pt = new XdmText { Id = new NodeId(PT), Document = new DocumentId(43), Value = "old", Parent = p.Id };
        foreach (var n in new XdmNode[] { p, pt, El(X, "x", [], doc: 43) })
            store.AddNode(n);
        string StateP() => $"p-held={store.GetNode(new NodeId(P)) is not null} p=[{Children(store, P)}]";
        return Capture(async () =>
        {
            var engine = new QueryEngine(nodeProvider: store);
            using var context = engine.CreateContext();
            if (query)
            {
                var text = op switch
                {
                    "insert-before" => "insert node <x/> before $p",
                    "replace-node" => "replace node $p with <x/>",
                    "delete" => "delete node $p",
                    _ => "replace value of node $p with 'z'",
                };
                var compiled = engine.Compile("declare variable $p external; " + text);
                Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(e => e.Message)));
                context.SetExternalVariable("p", p);
                await foreach (var _ in compiled.ExecutionPlan!.ExecuteAsync(context)) { }
            }
            else
            {
                var pul = new PendingUpdateList();
                if (op == "delete") pul.AddDelete(p); else pul.AddReplaceValue(p, "z");
                PendingUpdateApplicator.ApplyUpdates(pul, context);
            }
            return StateP();
        }, StateP);
    }

    /// <summary>
    /// A query over an <see cref="XdmDocumentStore"/>; the result is CODE=&lt;code&gt; or "ok", and the number of
    /// nodes the run added to the store.
    /// </summary>
    private static Task<string> RunOnDocumentStore(string query)
    {
        var store = new XdmDocumentStore();
        var before = store.NodeCount;
        return Capture(async () =>
        {
            var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
            var compiled = engine.Compile(query);
            Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(e => e.Message)));
            await foreach (var _ in compiled.ExecutionPlan!.ExecuteAsync(engine.CreateContext())) { }
            return $"ok added={store.NodeCount - before}";
        }, () => $"added={store.NodeCount - before}");
    }

    public static TheoryData<string, string> Rows() => new()
    {
        // Unset: failed before the change (the store lists the node; its Parent is not set).
        { "unset query insert-before", "r=[x a b] r@=[] b=['t'] a-held=True" },
        { "unset query insert-after", "r=[a x b] r@=[] b=['t'] a-held=True" },
        { "unset query replace-node", "r=[x b] r@=[] b=['t'] a-held=False" },
        { "unset query delete", "r=[b] r@=[] b=['t'] a-held=False" },
        { "unset query insert-attribute-after", "r=[a b] r@=[k=1] b=['t'] a-held=True" },
        { "unset query xudy0024-before", "CODE=XUDY0024 r=[a b] r@=[] b=['t'] a-held=True" },
        { "unset pul insert-before", "r=[x a b] r@=[] b=['t'] a-held=True pul-left=0" },
        { "unset pul insert-after", "r=[a x b] r@=[] b=['t'] a-held=True pul-left=0" },
        { "unset pul replace-node", "r=[x b] r@=[] b=['t'] a-held=False pul-left=0" },
        { "unset pul delete", "r=[b] r@=[] b=['t'] a-held=False pul-left=0" },
        { "parentless pul delete", "p-held=True p=['old']" },
        { "two-parents pul delete", "CODE=XUDY9002 r=[a b] r@=[] b=['t' a] a-held=True" },
        { "unset query delete-attribute", "r=[a b] r@=[] b=['t'] a-held=True" },
        { "unset query replace-attribute", "r=[a b] r@=[k=2] b=['t'] a-held=True" },
        // Unset, passed before the change.
        { "unset query replace-value-text", "r=[a b] r@=[] b=['z'] a-held=True" },
        { "unset pul replace-value-text", "r=[a b] r@=[] b=['z'] a-held=True pul-left=0" },
        { "unset pul delete-attribute", "r=[a b] r@=[] b=['t'] a-held=True pul-left=0" },
        // Set: the spec results, before and after the change.
        { "set query insert-before", "r=[x a b] r@=[] b=['t'] a-held=True" },
        { "set query insert-after", "r=[a x b] r@=[] b=['t'] a-held=True" },
        { "set query replace-node", "r=[x b] r@=[] b=['t'] a-held=False" },
        { "set query delete", "r=[b] r@=[] b=['t'] a-held=False" },
        { "set query replace-value-text", "r=[a b] r@=[] b=['z'] a-held=True" },
        { "set query insert-attribute-after", "r=[a b] r@=[k=1] b=['t'] a-held=True" },
        { "set query xudy0024-before", "CODE=XUDY0024 r=[a b] r@=[] b=['t'] a-held=True" },
        { "set pul insert-before", "r=[x a b] r@=[] b=['t'] a-held=True pul-left=0" },
        { "set pul insert-after", "r=[a x b] r@=[] b=['t'] a-held=True pul-left=0" },
        { "set pul replace-node", "r=[x b] r@=[] b=['t'] a-held=False pul-left=0" },
        { "set pul delete", "r=[b] r@=[] b=['t'] a-held=False pul-left=0" },
        { "set pul replace-value-text", "r=[a b] r@=[] b=['z'] a-held=True pul-left=0" },
        { "set query delete-attribute", "r=[a b] r@=[] b=['t'] a-held=True" },
        { "set query replace-attribute", "r=[a b] r@=[k=2] b=['t'] a-held=True" },
        { "set pul delete-attribute", "r=[a b] r@=[] b=['t'] a-held=True pul-left=0" },
        // A node no node lists: no parent, before and after the change.
        { "parentless query insert-before", "CODE=XUDY0029 p-held=True p=['old']" },
        { "parentless query replace-node", "CODE=XUDY0009 p-held=True p=['old']" },
        { "parentless query delete", "p-held=True p=['old']" },
        { "parentless query replace-value", "p-held=True p=['z']" },
        { "parentless pul replace-value", "p-held=True p=['z']" },
        // fn:analyze-string returns an element with no parent (its parse document still lists it).
        { "analyze-string insert-before", "CODE=XUDY0029 added=" },
        { "analyze-string delete", "same" },
        { "analyze-string root", "true" },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task An_update_target_has_the_parent_that_lists_it(string row, string expected)
    {
        var parts = row.Split(' ');
        var actual = parts[0] switch
        {
            "unset" or "set" when parts[1] == "query" => await RunQuery(parts[0] == "set", parts[2]),
            "unset" or "set" => await RunPul(parts[0] == "set", parts[2]),
            "two-parents" => await RunPul(parentSet: false, parts[2], twoParents: true),
            "parentless" => await RunParentless(parts[2], parts[1] == "query"),
            "analyze-string" => await AnalyzeString(parts[1]),
            _ => throw new ArgumentException(row),
        };
        if (expected.EndsWith("added=", StringComparison.Ordinal))
            Assert.StartsWith(expected, actual, StringComparison.Ordinal);
        else
            Assert.Equal(expected, actual);
    }

    /// <summary>The string value of a query over an <see cref="XdmDocumentStore"/>.</summary>
    private static async Task<string> ValueOnDocumentStore(string query)
    {
        var store = new XdmDocumentStore();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile(query);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<string>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(engine.CreateContext()))
            items.Add(item?.ToString() ?? "");
        return string.Join(" ", items);
    }

    /// <summary>
    /// "insert-before": XUDY0029. "delete": no error, and the run adds as many nodes to the store as the same
    /// fn:analyze-string call alone ("same"); a delete of the result in its parse document removed one. "root": the
    /// result has no parent and is its own root ("true"), as F&amp;O 3.1 §5.6.5 makes it: a new element node.
    /// </summary>
    private static async Task<string> AnalyzeString(string op)
    {
        if (op == "insert-before")
            return await RunOnDocumentStore("insert node <x/> before analyze-string('a', 'a')");
        if (op == "root")
            return await ValueOnDocumentStore("let $r := analyze-string('a', 'a') return string(empty($r/..) and root($r) is $r)");
        var alone = await RunOnDocumentStore("string(analyze-string('a', 'a'))");
        var deleted = await RunOnDocumentStore("delete node analyze-string('a', 'a')");
        return alone == deleted ? "same" : $"alone: {alone}; delete: {deleted}";
    }
}
