using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The store is asked for the document order of a node only when the node is marked: the nodes of
/// the trees an update changed. Every node object whose id the store orders must be marked, or a
/// comparison of two unmarked nodes by id disagrees with the store's order of the same nodes, and
/// a sort is not one order. These tests hold node objects as a host does: objects from before an
/// update (an update replaces the object of a node whose children change), nodes of other trees
/// with the same tree ordinal, and subtrees an update took out of a changed tree.
/// </summary>
public class DocumentOrderMarksTests
{
    private readonly XdmDocumentStore _store = new();
    private readonly QueryEngine _engine;

    public DocumentOrderMarksTests() => _engine = new QueryEngine(nodeProvider: _store, documentResolver: _store);

    private async Task<List<object?>> RunAsync(string query, params (string Name, object? Value)[] variables)
    {
        var prolog = string.Concat(variables.Select(v => $"declare variable ${v.Name} external; "));
        var compiled = _engine.Compile(prolog + query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var context = _engine.CreateContext();
        foreach (var (name, value) in variables)
            context.SetExternalVariable(name, value);
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        return items;
    }

    private async Task<string> TextAsync(string query, params (string Name, object? Value)[] variables)
        => string.Join(" ", (await RunAsync(query, variables)).Select(i => i switch
        {
            bool b => b ? "true" : "false",
            _ => i?.ToString() ?? "",
        }));

    private async Task<XdmNode> NodeAsync(string query, params (string Name, object? Value)[] variables)
        => (XdmNode)(await RunAsync(query, variables)).Single()!;

    private static string Name(XdmNode node) => node switch
    {
        XdmElement e => e.LocalName,
        XdmDocument => "#document",
        _ => node.NodeKind.ToString(),
    };

    // Each pair is ordered one way, each triple agrees, and a sort from any start gives one list.
    private static List<XdmNode> ShouldBeOneTotalOrder(IReadOnlyList<XdmNode> nodes)
    {
        foreach (var a in nodes)
        {
            foreach (var b in nodes)
            {
                Math.Sign(XdmNode.CompareDocumentOrder(a, b)).Should()
                    .Be(-Math.Sign(XdmNode.CompareDocumentOrder(b, a)), $"{Name(a)} and {Name(b)} are ordered one way");
                foreach (var c in nodes)
                {
                    if (XdmNode.CompareDocumentOrder(a, b) < 0 && XdmNode.CompareDocumentOrder(b, c) < 0)
                        XdmNode.CompareDocumentOrder(a, c).Should().BeNegative($"{Name(a)} < {Name(b)} < {Name(c)}");
                }
            }
        }
        List<XdmNode>? first = null;
        for (var start = 0; start < nodes.Count; start++)
        {
            foreach (var reverse in new[] { false, true })
            {
                var shuffled = Enumerable.Range(0, nodes.Count).Select(i => nodes[(start + i) % nodes.Count]).ToList();
                if (reverse)
                    shuffled.Reverse();
                shuffled.Sort(XdmNode.CompareDocumentOrder);
                if (first is null)
                    first = shuffled;
                else
                    shuffled.Select(Name).Should().Equal(first.Select(Name));
            }
        }
        return first!;
    }

    // Objects of one node from before and after an update: an object replaced before the tree was
    // recorded (a rename), the parent's object from before an insert into it, a node an update
    // removed before, and the nodes as they are now.
    [Fact]
    public async Task Old_and_new_objects_of_the_nodes_of_a_changed_document_are_in_one_order()
    {
        _store.LoadFromString("<r><d/><a><b/></a></r>", "urn:test:d");
        const string R = "doc('urn:test:d')/r";
        var d = await NodeAsync($"{R}/d");
        var oldA = await NodeAsync($"{R}/a");
        var oldB = await NodeAsync($"{R}/a/b");
        await RunAsync($"delete node {R}/d");
        await RunAsync($"rename node {R}/a/b as 'b'");
        await RunAsync($"insert node <x/> into {R}/a");
        var current = (await RunAsync($"{R}/descendant-or-self::*")).Cast<XdmNode>().ToList();
        current.Select(Name).Should().Equal("r", "a", "b", "x");
        ReferenceEquals(current[1], oldA).Should().BeFalse("the insert replaced the object of a");
        ReferenceEquals(current[2], oldB).Should().BeFalse("the rename replaced the object of b");

        var sorted = ShouldBeOneTotalOrder([.. current, d, oldA, oldB]);

        // An old object is at the place of its node; the removed node is after the tree.
        sorted.Select(Name).Should().Equal("r", "a", "a", "b", "b", "x", "d");
        XdmNode.CompareDocumentOrder(oldA, current[1]).Should().Be(0);
        XdmNode.CompareDocumentOrder(oldB, current[3]).Should().BeNegative("b is before x");
        (await TextAsync("$old << $x", ("old", oldB), ("x", current[3]))).Should().Be("true");
    }

    // Constructed trees share one tree ordinal. After one of them changed, its nodes are marked;
    // the nodes of the other are not, and are compared by id with each other.
    [Fact]
    public async Task Nodes_of_a_changed_and_an_unchanged_constructed_tree_are_in_one_order()
    {
        var trees = (await RunAsync("(<t><a/><b/></t>, <u><v/><w/></u>)")).Cast<XdmNode>().ToList();
        trees[0].TreeOrdinal.Should().Be(trees[1].TreeOrdinal, "constructed trees share one tree ordinal");
        var a = await NodeAsync("$t/a", ("t", trees[0]));
        await RunAsync("insert node <x1/> before $a/../b", ("a", a));
        // A second update of the tree, which is already recorded: the new node is marked too.
        await RunAsync("insert node <x2/> after $a", ("a", a));
        // A node of the changed tree replaced after its tree was recorded.
        await RunAsync("rename node $a/../x1 as 'x1'", ("a", a));

        (await TextAsync("string-join(($a/.., $u)/descendant-or-self::* ! name(), ' ')", ("a", a), ("u", trees[1])))
            .Should().Be("t a x2 x1 b u v w");
        (await TextAsync("string-join(($u/w | $a/../x1 | $u/v | $a/../x2) ! name(), ' ')", ("a", a), ("u", trees[1])))
            .Should().Be("x2 x1 v w");
        (await TextAsync("($u/v << $a/../x2, $a/../x1 << $u/v)", ("a", a), ("u", trees[1]))).Should().Be("false true");

        var nodes = (await RunAsync("($a/.., $u)/descendant-or-self::*", ("a", a), ("u", trees[1]))).Cast<XdmNode>().ToList();
        ShouldBeOneTotalOrder([.. nodes, trees[0]]).Select(Name).Should().Equal("t", "t", "a", "x2", "x1", "b", "u", "v", "w");
    }

    // The return clause of a copy modify expression compares the copies at once: the copies the
    // modify clause changed are marked before it runs.
    [Fact]
    public async Task The_copies_are_marked_before_the_return_clause_compares_them()
    {
        (await TextAsync("copy $c := <y><y1/></y>, $d := <z><z1/></z> modify insert node <k/> into $c "
            + "return ($d/z1 << $c/k, $c/k << $d/z1, $c/y1 << $c/k, string-join(($d/z1 | $c/k | $c/y1) ! name(), ' '))"))
            .Should().Be("false true true y1 k z1");
    }

    // A subtree an update took out of a changed tree, held by a host: its order is the order it had
    // in the tree, not the order of its ids. (The object of a is taken after the insert: an object
    // from before an update that changed its children keeps the children it had.)
    [Theory]
    [InlineData("delete node doc('urn:test:d')/r/a")]
    [InlineData("replace node doc('urn:test:d')/r/a with <n/>")]
    public async Task A_subtree_an_update_took_out_of_a_changed_tree_keeps_its_order(string update)
    {
        _store.LoadFromString("<r><a><b1/><b2/></a><c/></r>", "urn:test:d");
        await RunAsync("insert node <x/> after doc('urn:test:d')/r/a/b1");
        var a = await NodeAsync("doc('urn:test:d')/r/a");

        await RunAsync(update);

        (await TextAsync("string-join($a//* ! name(), ' ')", ("a", a))).Should().Be("b1 x b2");
        (await TextAsync("string-join(($a/b2 | $a/x | $a/b1) ! name(), ' ')", ("a", a))).Should().Be("b1 x b2");
        (await TextAsync("($a/x << $a/b2, $a/b1 << $a/x)", ("a", a))).Should().Be("true true");
        ShouldBeOneTotalOrder((await RunAsync("$a/descendant-or-self::*", ("a", a))).Cast<XdmNode>().ToList())
            .Select(Name).Should().Equal("a", "b1", "x", "b2");

        // A second change in the subtree: an insert into a node of it.
        await RunAsync("insert node <q/> into $a/x", ("a", a));
        (await TextAsync("string-join($a//* ! name(), ' ')", ("a", a))).Should().Be("b1 x q b2");
        (await TextAsync("string-join(($a/b2 | $a/x/q | $a/b1 | $a/x) ! name(), ' ')", ("a", a))).Should().Be("b1 x q b2");
    }

    // The children an element's new value replaced are taken out of the tree too.
    [Fact]
    public async Task A_child_that_a_replaced_element_value_took_out_keeps_its_order()
    {
        _store.LoadFromString("<r><a><b><c/></b></a></r>", "urn:test:d");
        await RunAsync("insert node <x/> as first into doc('urn:test:d')/r/a/b");
        var b = await NodeAsync("doc('urn:test:d')/r/a/b");

        await RunAsync("replace value of node doc('urn:test:d')/r/a with 'v'");

        (await TextAsync("string(doc('urn:test:d')/r/a)")).Should().Be("v");
        (await TextAsync("(string-join(($b/c | $b/x) ! name(), ' '), $b/x << $b/c)", ("b", b))).Should().Be("x c true");
    }
}
