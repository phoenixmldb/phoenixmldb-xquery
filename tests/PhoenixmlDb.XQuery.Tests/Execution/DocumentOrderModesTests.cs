using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The store finds the document order of a changed tree in two ways: from the paths of the two nodes,
/// and from an index that a walk builds once the comparisons did the work of a walk. These tests run
/// each way on its own (<see cref="XdmDocumentStore.OrderModeForTests"/>) and the two together, and
/// compare them with a reference that reads only the public child and attribute lists.
/// </summary>
public class DocumentOrderModesTests
{
    private readonly XdmDocumentStore _store = new();
    private readonly QueryEngine _engine;

    public DocumentOrderModesTests() => _engine = new QueryEngine(nodeProvider: _store, documentResolver: _store);

    private async Task<List<object?>> RunAsync(string query, params (string Name, object? Value)[] variables)
    {
        var prolog = string.Concat(variables.Select(v => $"declare variable ${v.Name} external; "));
        var compiled = _engine.Compile(prolog + query);
        compiled.Success.Should().BeTrue(query + ": " + string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var context = _engine.CreateContext();
        foreach (var (name, value) in variables)
            context.SetExternalVariable(name, value);
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        return items;
    }

    private async Task<XdmNode> NodeAsync(string query, params (string Name, object? Value)[] variables)
        => (XdmNode)(await RunAsync(query, variables)).Single()!;

    // The reference: a walk of each root through the public lists (a node, its attributes, its
    // children), following a listed node only when it is in the store and its Parent is the owner.
    private Dictionary<NodeId, (int Root, int Position)> Reference(IReadOnlyList<XdmNode> roots)
    {
        var keys = new Dictionary<NodeId, (int Root, int Position)>();
        for (var r = 0; r < roots.Count; r++)
        {
            var position = 0;
            var pending = new Stack<XdmNode>();
            pending.Push(roots[r]);
            while (pending.Count > 0)
            {
                var node = pending.Pop();
                if (!keys.TryAdd(node.Id, (r, position++)))
                    continue;
                if (node is XdmElement element)
                {
                    foreach (var id in element.Attributes)
                    {
                        if (_store.GetNode(id) is XdmAttribute attribute && attribute.Parent == node.Id)
                            keys.TryAdd(id, (r, position++));
                    }
                }
                var children = node switch { XdmElement e => e.Children, XdmDocument d => d.Children, _ => [] };
                for (var i = children.Count - 1; i >= 0; i--)
                {
                    if (_store.GetNode(children[i]) is { } child and not XdmAttribute && child.Parent == node.Id)
                        pending.Push(child);
                }
            }
        }
        return keys;
    }

    private int[][] Signs(IReadOnlyList<XdmNode> nodes, int mode)
    {
        _store.OrderModeForTests = mode;
        var signs = new int[nodes.Count][];
        for (var i = 0; i < nodes.Count; i++)
        {
            signs[i] = new int[nodes.Count];
            for (var j = 0; j < nodes.Count; j++)
                signs[i][j] = Math.Sign(XdmNode.CompareDocumentOrder(nodes[i], nodes[j]));
        }
        _store.OrderModeForTests = 0;
        return signs;
    }

    // The two ways and the two together give the same sign for every pair, both ways round; the pairs
    // of one reference root have the reference's order; a sort gives a list where every pair agrees.
    private void ShouldAgree(IReadOnlyList<XdmNode> nodes, IReadOnlyList<XdmNode> roots, string where)
    {
        var together = Signs(nodes, 0);
        var paths = Signs(nodes, 2);
        var index = Signs(nodes, 1);
        var reference = Reference(roots);
        for (var i = 0; i < nodes.Count; i++)
        {
            for (var j = 0; j < nodes.Count; j++)
            {
                var pair = $"{where}: nodes {nodes[i].Id.Value} ({nodes[i].NodeKind}) and {nodes[j].Id.Value} ({nodes[j].NodeKind})";
                paths[i][j].Should().Be(index[i][j], pair + ": paths and index");
                together[i][j].Should().Be(index[i][j], pair + ": both ways together and index");
                paths[i][j].Should().Be(-paths[j][i], pair + ": one way");
                if (reference.TryGetValue(nodes[i].Id, out var a) && reference.TryGetValue(nodes[j].Id, out var b) && a.Root == b.Root)
                    paths[i][j].Should().Be(Math.Sign(a.Position.CompareTo(b.Position)), pair + ": the reference");
            }
        }
        var sorted = nodes.ToList();
        sorted.Sort(XdmNode.CompareDocumentOrder);
        for (var i = 0; i < sorted.Count; i++)
        {
            for (var j = i + 1; j < sorted.Count; j++)
                XdmNode.CompareDocumentOrder(sorted[i], sorted[j]).Should().BeLessThanOrEqualTo(0, $"{where}: the sorted list at {i} and {j}");
        }
    }

    private static ulong Next(ref ulong state, int bound)
    {
        state = state * 6364136223846793005UL + 1442695040888963407UL;
        return (state >> 33) % (ulong)bound;
    }

    // Random updates of a parsed document and of two constructed trees (one tree ordinal), copies of a
    // copy modify expression, and the subtrees that the updates take out. After each update every node
    // object the test saw is compared with every other: old objects too.
    [Theory]
    [InlineData(1UL)]
    [InlineData(2UL)]
    [InlineData(3UL)]
    [InlineData(4UL)]
    [InlineData(5UL)]
    [InlineData(6UL)]
    [InlineData(7UL)]
    [InlineData(8UL)]
    [InlineData(9UL)]
    [InlineData(10UL)]
    [InlineData(11UL)]
    [InlineData(12UL)]
    public async Task Paths_and_index_give_the_order_of_the_lists_after_random_updates(ulong seed)
    {
        var state = seed;
        var document = _store.LoadFromString("<r a='1'><e><f/>t1<g b='2'/></e><e><f/></e>t2<h><i><j/></i></h></r>", "urn:doc" + seed);
        var trees = await RunAsync("(<c1 x='1'><k/><l><m/></l></c1>, <c2><n/>t3<o y='2'/></c2>)");
        var roots = new List<XdmNode> { document };
        roots.AddRange(trees.Cast<XdmNode>());
        var seen = new List<XdmNode>();
        var seenObjects = new HashSet<XdmNode>(ReferenceEqualityComparer.Instance);
        for (var step = 0; step < 30; step++)
        {
            var current = roots.Select(r => _store.GetNode(r.Id) ?? r).ToList();
            var placed = Reference(current).Keys.Select(id => _store.GetNode(id)).OfType<XdmNode>().ToList();
            foreach (var node in placed)
            {
                if (seenObjects.Add(node))
                    seen.Add(node);
            }
            var nodes = seen.Count <= 120 ? seen : seen.Where((_, i) => i % ((seen.Count / 120) + 1) == 0).ToList();
            ShouldAgree(nodes, current, $"seed {seed}, before step {step}");

            var k = step + 1;
            var candidates = placed.Where(n => n is not XdmDocument).ToList();
            var target = candidates[(int)Next(ref state, candidates.Count)];
            var parentInTable = target.Parent is { } p && _store.GetNode(p) is not null && !roots.Any(r => r.Id == target.Id);
            string? query = (Next(ref state, 12), target) switch
            {
                (0, XdmElement) => $"insert node <n{k} a='{k}'><m{k}/></n{k}> as first into $t",
                (1, XdmElement) => $"insert node (<p{k}/>, 'x{k}') as last into $t",
                (2, XdmElement) => $"insert node attribute b{k} {{'v'}} into $t",
                (3, XdmElement) => $"replace value of node $t with 'v{k}'",
                (4, not XdmAttribute) when parentInTable => $"insert node <q{k}><s{k}/></q{k}> before $t",
                (5, not XdmAttribute) when parentInTable => $"insert node ('y{k}', <u{k}/>) after $t",
                (6, _) when parentInTable => "delete node $t",
                (7, not XdmAttribute) when parentInTable => $"replace node $t with <r{k}><s{k}/>z{k}</r{k}>",
                (8, XdmAttribute) when parentInTable => $"replace node $t with attribute c{k} {{'w'}}",
                (9, XdmElement or XdmAttribute) => $"rename node $t as 'z{k}'",
                (10, XdmElement) => $"copy $c := $t modify insert node <w{k}/> as first into $c return $c",
                (11, not XdmAttribute) when parentInTable => "delete node $t",
                _ => null,
            };
            if (query is null)
                continue;
            if (query.StartsWith("delete", StringComparison.Ordinal) || query.StartsWith("replace node", StringComparison.Ordinal))
            {
                // A taken-out element with children keeps its order: a root of the reference.
                if (target is XdmElement { Children.Count: > 0 } or XdmDocument { Children.Count: > 0 })
                    roots.Add(target);
            }
            var result = await RunAsync(query, ("t", target));
            if (result.SingleOrDefault() is XdmNode copy)
                roots.Add(copy);
        }
    }

    // Threads compare pairs of one changed tree at the same time. The comparisons by paths reach the
    // cost of a walk while they run, so threads switch to the index at different times.
    [Fact]
    public async Task Threads_that_compare_at_the_same_time_get_the_order_of_the_lists()
    {
        var document = _store.LoadFromString(
            "<r>" + string.Concat(Enumerable.Range(0, 300).Select(i => $"<e i='{i}'><f/><g>t</g></e>")) + "</r>", "urn:threads");
        var root = (XdmElement)_store.GetNode(document.Children.Single())!;
        for (var round = 0; round < 3; round++)
        {
            var targets = new[] { 5, 150, 290 }.Select(i => _store.GetNode(root.Children[i])!).ToList();
            foreach (var target in targets)
                await RunAsync($"insert node <n{round}><o/></n{round}> before $t", ("t", target));
            var current = _store.GetNode(document.Id)!;
            var reference = Reference([current]);
            var nodes = reference.Keys.Select(id => _store.GetNode(id)!).ToList();
            var ordinal = nodes[0].TreeOrdinal;
            _store.OrderStateForTests(ordinal)!.Value.LiveBuilt.Should().BeFalse("the update made the index old");
            var wrong = 0;
            var start = new Barrier(8);
            var threads = Enumerable.Range(0, 8).Select(t => Task.Run(() =>
            {
                var state = (ulong)(t + 1 + (round * 8));
                start.SignalAndWait();
                for (var n = 0; n < 20_000; n++)
                {
                    var a = nodes[(int)Next(ref state, nodes.Count)];
                    var b = nodes[(int)Next(ref state, nodes.Count)];
                    if (Math.Sign(XdmNode.CompareDocumentOrder(a, b)) != Math.Sign(reference[a.Id].Position.CompareTo(reference[b.Id].Position)))
                        Interlocked.Increment(ref wrong);
                }
            })).ToArray();
            await Task.WhenAll(threads);
            wrong.Should().Be(0, $"round {round}");
            _store.OrderStateForTests(ordinal)!.Value.LiveBuilt.Should().BeTrue($"round {round}: the comparisons did the work of a walk");
        }
    }

    // The size of a part is counted when nodes join and when they leave, so that it stays the number of
    // placed nodes when no walk counts it again: small reads only, which do not build the index.
    [Fact]
    public async Task The_counted_size_stays_the_number_of_placed_nodes_after_many_updates_with_no_index()
    {
        var document = _store.LoadFromString("<r>" + string.Concat(Enumerable.Range(0, 50).Select(_ => "<e><f/></e>")) + "</r>", "urn:size");
        var root = _store.GetNode(document.Children.Single())!;
        var first = _store.GetNode(((XdmElement)root).Children[0])!;
        var second = _store.GetNode(((XdmElement)root).Children[1])!;
        var detachedRoots = new List<XdmNode>();
        void SizesShouldBeExact(string where)
        {
            var state = _store.OrderStateForTests(first.TreeOrdinal)!.Value;
            state.LiveBuilt.Should().BeFalse(where + ": no index");
            state.Live.Should().Be(Reference([_store.GetNode(document.Id)!]).Count, where + ": the placed nodes of the document");
            state.Detached.Should().Be(Reference(detachedRoots).Count, where + ": the placed nodes of the taken-out subtrees");
        }
        for (var round = 0; round < 1000; round++)
        {
            await RunAsync("insert node <n><m/><o/></n> into $r", ("r", _store.GetNode(root.Id)));
            detachedRoots.Add(await NodeAsync("$r/n", ("r", _store.GetNode(root.Id))));
            await RunAsync("delete node $r/n", ("r", _store.GetNode(root.Id)));
            (await RunAsync("$a << $b", ("a", first), ("b", second))).Single().Should().Be(true);
        }
        SizesShouldBeExact("after the inserts and deletes");

        // A subtree that joins, a replaced node, a replaced element value, a subtree taken out two times.
        await RunAsync("insert node <j><k a='1'/><l/></j> as first into $r", ("r", _store.GetNode(root.Id)));
        SizesShouldBeExact("a subtree joined");
        var replaced = _store.GetNode(((XdmElement)_store.GetNode(root.Id)!).Children[3])!;
        detachedRoots.Add(replaced);
        await RunAsync("replace node $e with <p><q/></p>", ("e", replaced));
        SizesShouldBeExact("a node replaced");
        var valued = _store.GetNode(((XdmElement)_store.GetNode(root.Id)!).Children[4])!;
        await RunAsync("replace value of node $e with 'v'", ("e", valued));
        SizesShouldBeExact("an element value replaced");
        var outer = _store.GetNode(((XdmElement)_store.GetNode(root.Id)!).Children[0])!;
        detachedRoots.Add(outer);
        await RunAsync("delete node $j", ("j", outer));
        SizesShouldBeExact("a subtree taken out");
        var inner = _store.GetNode(((XdmElement)outer).Children[0])!;
        await RunAsync("delete node $k", ("k", inner));
        SizesShouldBeExact("a node of a taken-out subtree taken out");

        // A node in the node table that its parent does not list: not placed, so not counted.
        var unlisted = await NodeAsync("<u/>");
        unlisted.Parent = root.Id;
        ((IUpdatableNodeStore)_store).RemoveNode(unlisted.Id);
        SizesShouldBeExact("a node that is not placed removed");
    }

    // A removal forgets only the order of its own tree ordinal: the index of another changed document
    // is used again, and both orders are the order of the lists.
    [Fact]
    public async Task A_removal_forgets_only_the_order_of_its_tree_ordinal()
    {
        var one = _store.LoadFromString("<r><a/><b/><c/></r>", "urn:one");
        var two = _store.LoadFromString("<r><a/><b/><c/></r>", "urn:two");
        var roots = new List<XdmNode>();
        foreach (var document in new[] { one, two })
        {
            await RunAsync("insert node <x/> as first into $d/r", ("d", document));
            roots.Add(_store.GetNode(document.Id)!);
        }
        var nodes = Reference(roots).Keys.Select(id => _store.GetNode(id)!).ToList();
        ShouldAgree(nodes, roots, "before the removal");
        _store.OrderModeForTests = 1;
        XdmNode.CompareDocumentOrder(nodes[^1], nodes[^2]);
        XdmNode.CompareDocumentOrder(nodes[0], nodes[1]);
        _store.OrderModeForTests = 0;
        _store.OrderStateForTests(one.TreeOrdinal)!.Value.LiveBuilt.Should().BeTrue();
        _store.OrderStateForTests(two.TreeOrdinal)!.Value.LiveBuilt.Should().BeTrue();

        await RunAsync("delete node $d/r/b", ("d", _store.GetNode(one.Id)));
        _store.OrderStateForTests(one.TreeOrdinal)!.Value.LiveBuilt.Should().BeFalse("the removal changed this tree");
        _store.OrderStateForTests(two.TreeOrdinal)!.Value.LiveBuilt.Should().BeTrue("the removal did not change this tree");
        roots = [_store.GetNode(one.Id)!, _store.GetNode(two.Id)!];
        ShouldAgree(Reference(roots).Keys.Select(id => _store.GetNode(id)!).Concat(nodes).Distinct().ToList(), roots, "after the removal");
    }

    // A taken-out element is the root of its subtree only when it has children; its attributes are then
    // after it and before its children. With no children, it and its attributes are compared by id.
    [Fact]
    public async Task A_taken_out_element_with_children_keeps_its_attributes_between_it_and_its_children()
    {
        var document = _store.LoadFromString("<r><a x='1' y='2'><b/><c/></a><d z='3'/></r>", "urn:attributes");
        await RunAsync("insert node <n/> as first into $d/r", ("d", document));
        var root = (XdmElement)_store.GetNode(_store.GetNode(document.Id) is XdmDocument d ? d.Children.Single() : default)!;
        var withChildren = (XdmElement)_store.GetNode(root.Children[1])!;
        var withoutChildren = (XdmElement)_store.GetNode(root.Children[2])!;
        var held = new List<XdmNode> { withChildren, withoutChildren };
        held.AddRange(withChildren.Attributes.Concat(withChildren.Children).Concat(withoutChildren.Attributes).Select(id => _store.GetNode(id)!));
        await RunAsync("delete node ($a, $d)", ("a", withChildren), ("d", withoutChildren));

        var roots = new List<XdmNode> { _store.GetNode(document.Id)!, withChildren };
        ShouldAgree(held, roots, "after the removal");
        var x = held[2];
        var b = held[4];
        XdmNode.CompareDocumentOrder(withChildren, x).Should().BeNegative("the element before its attribute");
        XdmNode.CompareDocumentOrder(x, b).Should().BeNegative("an attribute before the children");
        var z = held[6];
        Math.Sign(XdmNode.CompareDocumentOrder(withoutChildren, z)).Should().Be(withoutChildren.Id.Value.CompareTo(z.Id.Value), "by id");
        _store.OrderStateForTests(document.TreeOrdinal)!.Value.Detached.Should().Be(5, "the subtree of a: a, two attributes, two children");
    }

    // A host's list puts a recorded root under a node of another recorded tree, between two nodes the
    // same update places under that node: the root is a root no more, and the later node is placed.
    [Fact]
    public async Task A_recorded_root_that_a_host_list_puts_under_a_node_is_ordered_in_that_tree()
    {
        var trees = await RunAsync("(<t1><p/><q/></t1>, <t2><s/></t2>)");
        var t1 = (XdmElement)trees[0]!;
        var t2 = (XdmElement)trees[1]!;
        await RunAsync("insert node <a/> as first into $t", ("t", t1));
        await RunAsync("insert node <b/> as first into $t", ("t", t2));
        var p = _store.GetNode(((XdmElement)_store.GetNode(t1.Id)!).Children[1])!;
        var store = (IUpdatableNodeStore)_store;
        var fresh = await NodeAsync("<f/>");
        var t2Now = _store.GetNode(t2.Id)!;
        t2Now.Parent = p.Id;
        store.InsertChild(p.Id, t2.Id, 0);
        fresh.Parent = p.Id;
        store.InsertChild(p.Id, fresh.Id, 1);
        var roots = new List<XdmNode> { _store.GetNode(t1.Id)! };
        var nodes = Reference(roots).Keys.Select(id => _store.GetNode(id)!).ToList();
        nodes.Should().Contain(n => n.Id == t2.Id).And.Contain(n => n.Id == fresh.Id);
        ShouldAgree(nodes, roots, "after the host's list");
        var q = _store.GetNode(((XdmElement)_store.GetNode(t1.Id)!).Children[2])!;
        var s = _store.GetNode(((XdmElement)_store.GetNode(t2.Id)!).Children[1])!;
        XdmNode.CompareDocumentOrder(s, q).Should().BeNegative("s is now inside p, before q");
        XdmNode.CompareDocumentOrder(s, fresh).Should().BeNegative("s is in t2, which is before f under p");
    }

    // A node whose stored Parent does not list it is not placed, in both ways: a leaf that a host took out
    // of its parent's list only, and a node that a host gave another Parent. It is compared by id.
    [Fact]
    public async Task A_node_whose_stored_parent_does_not_list_it_is_not_placed()
    {
        var document = _store.LoadFromString("<r><a/><b><c/></b><d/><e/></r>", "urn:parent");
        await RunAsync("insert node <n/> as first into $d/r", ("d", document));
        var root = (XdmElement)_store.GetNode(((XdmDocument)_store.GetNode(document.Id)!).Children[0])!;
        var held = Reference([_store.GetNode(document.Id)!]).Keys.Select(id => _store.GetNode(id)!).ToList();
        var a = _store.GetNode(root.Children[1])!;
        var e = _store.GetNode(root.Children[4])!;
        var b = (XdmElement)_store.GetNode(root.Children[2])!;
        ((IUpdatableNodeStore)_store).RemoveChild(root.Id, a.Id);
        e.Parent = b.Id;
        var roots = new List<XdmNode> { _store.GetNode(document.Id)! };
        var reference = Reference(roots);
        reference.Should().NotContainKey(a.Id).And.NotContainKey(e.Id);
        ShouldAgree(held, roots, "after the host's changes");
        foreach (var node in new[] { a, e })
        {
            foreach (var other in held.Where(n => !reference.ContainsKey(n.Id)))
                Math.Sign(XdmNode.CompareDocumentOrder(node, other)).Should().Be(node.Id.Value.CompareTo(other.Id.Value), "not placed: by id");
        }
    }

    // A host's list puts an element under its own child: a cycle of parents. The nodes of the cycle are
    // not placed (no root reaches them); a comparison ends, and the order stays one order.
    [Fact]
    public async Task A_cycle_that_a_host_list_makes_ends_and_keeps_one_order()
    {
        var document = _store.LoadFromString("<r><a><b><c/></b></a><d/></r>", "urn:cycle");
        await RunAsync("insert node <n/> as first into $d/r", ("d", document));
        var root = (XdmElement)_store.GetNode(((XdmDocument)_store.GetNode(document.Id)!).Children[0])!;
        var a = _store.GetNode(root.Children[1])!;
        var b = _store.GetNode(((XdmElement)a).Children[0])!;
        var held = Reference([_store.GetNode(document.Id)!]).Keys.Select(id => _store.GetNode(id)!).ToList();
        var store = (IUpdatableNodeStore)_store;
        store.RemoveChild(root.Id, a.Id);
        a.Parent = b.Id;
        store.InsertChild(b.Id, a.Id, 0);
        var roots = new List<XdmNode> { _store.GetNode(document.Id)! };
        var compare = Task.Run(() => ShouldAgree(held.Select(n => _store.GetNode(n.Id) ?? n).ToList(), roots, "after the cycle"));
        await compare.WaitAsync(TimeSpan.FromSeconds(60));
    }

    // A taken-out subtree that a host places again, under a node of a tree with another tree ordinal,
    // and that an update then takes out again: the order after each step.
    [Fact]
    public async Task A_subtree_taken_out_placed_again_in_another_ordinal_and_taken_out_again_keeps_one_order()
    {
        var one = _store.LoadFromString("<r><a><b/><c/></a><d/></r>", "urn:again1");
        var two = _store.LoadFromString("<s><t/><u/></s>", "urn:again2");
        await RunAsync("insert node <n/> as first into $d/r", ("d", one));
        await RunAsync("insert node <m/> as first into $d/s", ("d", two));
        var a = _store.GetNode(((XdmElement)_store.GetNode(((XdmDocument)_store.GetNode(one.Id)!).Children[0])!).Children[1])!;
        var held = Reference([a]).Keys.Select(id => _store.GetNode(id)!).ToList();
        IReadOnlyList<XdmNode> Roots(params XdmNode[] more) => [_store.GetNode(one.Id)!, _store.GetNode(two.Id)!, .. more];
        await RunAsync("delete node $a", ("a", a));
        ShouldAgree(held.Concat(Reference(Roots()).Keys.Select(id => _store.GetNode(id)!)).ToList(), Roots(a), "taken out");

        var s = _store.GetNode(((XdmDocument)_store.GetNode(two.Id)!).Children[0])!;
        a.Parent = s.Id;
        _store.RegisterNode(a);
        ((IUpdatableNodeStore)_store).InsertChild(s.Id, a.Id, 1);
        a.TreeOrdinal.Should().Be(two.TreeOrdinal, "it joined the tree of the other ordinal");
        ShouldAgree(held.Concat(Reference(Roots()).Keys.Select(id => _store.GetNode(id)!)).ToList(), Roots(), "placed again");

        await RunAsync("delete node $a", ("a", _store.GetNode(a.Id)));
        ShouldAgree(held.Concat(Reference(Roots()).Keys.Select(id => _store.GetNode(id)!)).ToList(), Roots(a), "taken out again");
    }

    // A host registers a new object for a node of a changed tree, with its children in another order,
    // after an index of the tree was built: the order is the new object's.
    [Fact]
    public async Task A_new_object_for_a_node_gives_the_order_of_its_lists()
    {
        var document = _store.LoadFromString("<r><a/><b/><c/></r>", "urn:register");
        await RunAsync("insert node <x/> as last into $d/r", ("d", document));
        var root = (XdmElement)_store.GetNode(((XdmDocument)_store.GetNode(document.Id)!).Children[0])!;
        var children = root.Children.Select(id => _store.GetNode(id)!).ToList();
        _store.OrderModeForTests = 1;
        XdmNode.CompareDocumentOrder(children[0], children[1]).Should().BeNegative();
        _store.OrderModeForTests = 0;

        // A new object that the host makes itself: it is not marked until the store marks it.
        var replacement = new XdmElement
        {
            Id = root.Id, Document = root.Document, Parent = root.Parent, TreeOrdinal = root.TreeOrdinal,
            LocalName = root.LocalName, Namespace = root.Namespace, Attributes = root.Attributes,
            Children = root.Children.Reverse().ToList(), NamespaceDeclarations = root.NamespaceDeclarations,
        };
        _store.RegisterNode(replacement);
        var roots = new List<XdmNode> { _store.GetNode(document.Id)! };
        ShouldAgree(children.Prepend(root).Append(_store.GetNode(root.Id)!).ToList(), roots, "after the new object");
        XdmNode.CompareDocumentOrder(children[0], children[1]).Should().BePositive("a is now after b");

        // A new object whose list places a node that no tree held before, as its first child.
        var added = new XdmElement
        {
            Id = ((INodeBuilder)_store).AllocateId(), Document = root.Document, Parent = root.Id, TreeOrdinal = root.TreeOrdinal,
            LocalName = "z", Namespace = root.Namespace, Attributes = [], Children = [], NamespaceDeclarations = [],
            StringValueResolver = _ => "",
        };
        _store.RegisterNode(added);
        var current = (XdmElement)_store.GetNode(root.Id)!;
        _store.RegisterNode(NodeReplacement.Element(current, children: [added.Id, .. current.Children]));
        ShouldAgree(children.Prepend(root).Append(added).ToList(), roots, "after a new object that lists a new node first");
        XdmNode.CompareDocumentOrder(added, children[0]).Should().BeNegative("z is the first child");
    }

    // A list that holds a node two times: the first entry counts. A host's RemoveChild removes the first
    // entry only; the node is then taken out (a root of its own), and its second entry is not walked.
    [Fact]
    public async Task A_list_that_holds_a_node_two_times_uses_the_first_entry()
    {
        var document = _store.LoadFromString("<r><a><x/></a><b/><c/></r>", "urn:twice");
        await RunAsync("insert node <n/> as first into $d/r", ("d", document));
        var root = (XdmElement)_store.GetNode(((XdmDocument)_store.GetNode(document.Id)!).Children[0])!;
        var a = _store.GetNode(root.Children[1])!;
        var b = _store.GetNode(root.Children[2])!;
        var store = (IUpdatableNodeStore)_store;
        store.InsertChild(root.Id, a.Id, 3);
        IReadOnlyList<XdmNode> Roots(params XdmNode[] more) => [_store.GetNode(document.Id)!, .. more];
        var held = Reference(Roots()).Keys.Select(id => _store.GetNode(id)!).ToList();
        ShouldAgree(held, Roots(), "a listed two times");
        XdmNode.CompareDocumentOrder(_store.GetNode(a.Id)!, b).Should().BeNegative("the first entry of a is before b");

        // The removal takes a out: it is the root of its own subtree, and the second entry is not walked.
        store.RemoveChild(root.Id, a.Id);
        ShouldAgree(held.Select(n => _store.GetNode(n.Id) ?? n).ToList(), [_store.GetNode(a.Id)!, .. Roots()], "the first entry removed");
    }

    // A host's list moves a node out of a taken-out subtree, into the live tree of the same ordinal, after
    // the index of the taken-out subtrees was built: that index is not used for the node again.
    [Fact]
    public async Task A_node_a_host_moves_out_of_a_taken_out_subtree_is_ordered_in_its_new_tree()
    {
        var document = _store.LoadFromString("<r><a><b><c/><d/></b></a><e/><f/></r>", "urn:moveout");
        await RunAsync("insert node <n/> as first into $d/r", ("d", document));
        var root = (XdmElement)_store.GetNode(((XdmDocument)_store.GetNode(document.Id)!).Children[0])!;
        var a = _store.GetNode(root.Children[1])!;
        var held = Reference([_store.GetNode(document.Id)!]).Keys.Select(id => _store.GetNode(id)!).ToList();
        await RunAsync("delete node $a", ("a", a));
        IReadOnlyList<XdmNode> Roots() => [_store.GetNode(document.Id)!, a];
        _store.OrderModeForTests = 1;
        ShouldAgree(held, Roots(), "taken out");
        _store.OrderModeForTests = 1;
        foreach (var x in held)
            XdmNode.CompareDocumentOrder(x, held[0]);
        _store.OrderModeForTests = 0;
        _store.OrderStateForTests(document.TreeOrdinal)!.Value.DetachedBuilt.Should().BeTrue();

        var c = _store.GetNode(((XdmElement)_store.GetNode(((XdmElement)a).Children[0])!).Children[0])!;
        var e = _store.GetNode(((XdmElement)_store.GetNode(root.Id)!).Children[1])!;
        c.Parent = e.Id;
        ((IUpdatableNodeStore)_store).InsertChild(e.Id, c.Id, 0);
        // The first comparison after the move, before a comparison builds the index of the live tree.
        var f = _store.GetNode(((XdmElement)_store.GetNode(root.Id)!).Children[2])!;
        var first = Math.Sign(XdmNode.CompareDocumentOrder(c, f));
        _store.OrderModeForTests = 2;
        first.Should().Be(Math.Sign(XdmNode.CompareDocumentOrder(c, f)), "the first comparison after the move");
        _store.OrderModeForTests = 0;
        ShouldAgree(held.Select(n => _store.GetNode(n.Id) ?? n).ToList(), Roots(), "c moved under e");
        XdmNode.CompareDocumentOrder(c, f).Should().BeNegative("c is in e, before f");
    }

    // A host registers a new object for a node of one recorded tree, whose list holds the root of a tree
    // that was recorded before it: that root is not a top now, and both ways order its nodes in the tree.
    [Fact]
    public async Task A_new_object_that_lists_a_recorded_root_orders_that_tree_inside_it()
    {
        var trees = await RunAsync("(<t2><s/><u/></t2>, <t1><p/><q/></t1>)");
        var t2 = (XdmElement)trees[0]!;
        var t1 = (XdmElement)trees[1]!;
        await RunAsync("insert node <b/> as first into $t", ("t", t2));
        await RunAsync("insert node <a/> as first into $t", ("t", t1));
        var p = (XdmElement)_store.GetNode(((XdmElement)_store.GetNode(t1.Id)!).Children[1])!;
        var held = Reference([_store.GetNode(t1.Id)!, _store.GetNode(t2.Id)!]).Keys.Select(id => _store.GetNode(id)!).ToList();
        _store.GetNode(t2.Id)!.Parent = p.Id;
        _store.RegisterNode(NodeReplacement.Element(p, children: [.. p.Children, t2.Id]));
        IReadOnlyList<XdmNode> Roots() => [_store.GetNode(t1.Id)!];
        Reference(Roots()).Should().ContainKey(t2.Id);
        ShouldAgree(held.Select(n => _store.GetNode(n.Id) ?? n).ToList(), Roots(), "t2 listed by p");
        var s = _store.GetNode(((XdmElement)_store.GetNode(t2.Id)!).Children[1])!;
        var q = _store.GetNode(((XdmElement)_store.GetNode(t1.Id)!).Children[2])!;
        XdmNode.CompareDocumentOrder(s, q).Should().BeNegative("s is in p, before q");
    }

    // Every object that the store held for a placed node is marked, so that two objects of one node have
    // one key: a host's old object after a host's RegisterNode (before any tree was changed, and while
    // another tree is recorded), an old object of a rename, and nodes copied from another store.
    [Fact]
    public async Task Every_object_the_store_held_for_a_placed_node_keeps_the_place_of_its_node()
    {
        var one = _store.LoadFromString("<r><a x='1'><b/></a><c/></r>", "urn:held1");
        var two = _store.LoadFromString("<s><d/><e/></s>", "urn:held2");
        var other = new XdmDocumentStore().LoadFromString("<o k='1'><p/></o>", "urn:held3");
        XdmElement Child(XdmDocument d, int i) => (XdmElement)_store.GetNode(((XdmElement)_store.GetNode(((XdmDocument)_store.GetNode(d.Id)!).Children[0])!).Children[i])!;
        XdmElement Copy(XdmElement e) => new()
        {
            Id = e.Id, Document = e.Document, Parent = e.Parent, TreeOrdinal = e.TreeOrdinal, LocalName = e.LocalName,
            Namespace = e.Namespace, Attributes = e.Attributes, Children = e.Children, NamespaceDeclarations = e.NamespaceDeclarations,
            StringValueResolver = _ => "",
        };
        var held = new List<XdmNode>();

        // A host's new object before any tree was changed.
        var a = Child(one, 0);
        held.Add(a);
        _store.RegisterNode(Copy(a));
        await RunAsync("insert node <n/> as first into $d/r", ("d", one));
        // An old object of a rename, and a new object for a node of a tree that is not recorded while
        // another tree is recorded.
        var c = Child(one, 2);
        held.Add(c);
        await RunAsync("rename node $c as 'c2'", ("c", c));
        var d = Child(two, 0);
        held.Add(d);
        _store.RegisterNode(Copy(d));
        await RunAsync("insert node <m/> as first into $d/s, insert node $o/o into $d/s", ("d", two), ("o", other));
        // A host's new object for the root of a subtree that an update took out.
        var b = Child(one, 1);
        held.Add(b);
        await RunAsync("delete node $b", ("b", b));
        _store.RegisterNode(Copy(b));

        IReadOnlyList<XdmNode> roots = [_store.GetNode(one.Id)!, _store.GetNode(two.Id)!, _store.GetNode(b.Id)!];
        var nodes = Reference(roots).Keys.Select(id => _store.GetNode(id)!).Concat(held).ToList();
        ShouldAgree(nodes, roots, "after the new objects and the updates");
        foreach (var old in held)
            XdmNode.CompareDocumentOrder(old, _store.GetNode(old.Id)!).Should().Be(0, $"the old and the new object of node {old.Id.Value}");
    }

    // A copy modify expression whose query store is a host's wrapper around an XdmDocumentStore: the
    // copies are in the wrapped store, which orders the changed copy.
    [Fact]
    public async Task A_copy_in_a_store_that_a_host_wraps_has_the_order_of_its_lists()
    {
        var engine = new QueryEngine(nodeProvider: new Wrapper(_store), documentResolver: new Wrapper(_store));
        var compiled = engine.Compile("string-join((copy $d := <r><h>70</h><h>20</h></r> modify insert node <h>15</h> after $d/h[1] return $d//h) ! string(), ',')");
        compiled.Success.Should().BeTrue();
        var items = new List<object?>();
        await foreach (var item in engine.ExecuteAsync(compiled.ExecutionPlan!))
            items.Add(item);
        items.Single().Should().Be("70,15,20");
    }

    private sealed class Wrapper(XdmDocumentStore inner) : INodeProvider, INodeBuilder, IDocumentResolver
    {
        public XdmNode? GetNode(NodeId id) => inner.GetNode(id);
        public NodeId AllocateId() => ((INodeBuilder)inner).AllocateId();
        public void RegisterNode(XdmNode node) => ((INodeBuilder)inner).RegisterNode(node);
        public NamespaceId InternNamespace(string uri) => ((INodeBuilder)inner).InternNamespace(uri);
        public string? GetNamespaceUri(NamespaceId id) => ((INodeStore)inner).GetNamespaceUri(id);
        public IEnumerable<XdmAttribute> GetAttributes(XdmElement element) => ((INodeStore)inner).GetAttributes(element);
        public XdmDocument? ResolveDocument(string uri) => inner.ResolveDocument(uri);
        public bool IsDocumentAvailable(string uri) => inner.IsDocumentAvailable(uri);
        public IEnumerable<XdmNode> ResolveCollection(string? uri) => inner.ResolveCollection(uri);
    }
}
