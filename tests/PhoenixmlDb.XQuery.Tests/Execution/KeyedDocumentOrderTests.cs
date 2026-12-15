using System.Reflection;
using System.Text;
using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// Documents loaded with a document order key
/// (<see cref="XdmDocumentStore.LoadFromString(string, string?, ReadOnlySpan{byte})"/>) are in the
/// order of their keys, on every query path, and not in the order they were loaded.
/// </summary>
/// <remarks>
/// Each test that checks key order loads the documents in both orders: when the load order is the
/// key order, a store that ignores the keys passes too.
/// </remarks>
public class KeyedDocumentOrderTests
{
    internal const string A = "urn:test:a";
    internal const string B = "urn:test:b";

    internal static string Xml(string name)
        => $"<r xmlns:p='urn:p'><x p:at='{name}'>{name}1</x><x>{name}2</x></r>";

    /// <summary>A store with the documents "a" (key "a") and "b" (key "b"), loaded b first or a first.</summary>
    internal static (XdmDocumentStore Store, QueryEngine Engine) TwoKeyed(bool bFirst)
    {
        var store = new XdmDocumentStore();
        if (bFirst)
        {
            store.LoadFromString(Xml("b"), B, "b"u8);
            store.LoadFromString(Xml("a"), A, "a"u8);
        }
        else
        {
            store.LoadFromString(Xml("a"), A, "a"u8);
            store.LoadFromString(Xml("b"), B, "b"u8);
        }
        return (store, new QueryEngine(nodeProvider: store, documentResolver: store));
    }

    internal static async Task<List<object?>> ItemsAsync(QueryEngine engine, string query)
    {
        var compiled = engine.Compile(query, new CompilationOptions { AllowNamespaceAxis = true });
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<object?>();
        await foreach (var item in engine.ExecuteAsync(compiled.ExecutionPlan!))
            items.Add(item);
        return items;
    }

    internal static async Task<string> RunAsync(QueryEngine engine, string query)
        => string.Join(" ", (await ItemsAsync(engine, query)).Select(i => i is XdmNode n ? n.StringValue : i?.ToString()));

    internal static async Task<List<XdmNode>> NodesAsync(QueryEngine engine, string query)
        => (await ItemsAsync(engine, query)).Cast<XdmNode>().ToList();

    /// <summary>Core's mark that makes <see cref="XdmNode.CompareDocumentOrder"/> ask the store (internal to Core).</summary>
    internal static bool Marked(XdmNode node)
        => (bool)typeof(XdmNode).GetProperty("AsksStoreForOrder", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(node)!;

    // Each query of a key-order path, and its result when "a" is before "b".
    public static TheoryData<string, string, bool> Paths
    {
        get
        {
            var data = new TheoryData<string, string, bool>();
            foreach (var bFirst in new[] { true, false })
            {
                data.Add($"(doc('{A}')//x | doc('{B}')//x)!string()", "a1 a2 b1 b2", bFirst);
                data.Add($"(doc('{B}'), doc('{A}'))//x/string()", "a1 a2 b1 b2", bFirst);
                data.Add($"doc('{A}')//x[2] << doc('{B}')//x[1]", "True", bFirst);
                data.Add($"doc('{A}')//x[2] >> doc('{B}')//x[1]", "False", bFirst);
                data.Add($"doc('{B}')//x[1] << doc('{A}')//x[2]", "False", bFirst);
                data.Add($"((doc('{B}')//x, doc('{A}')//x) intersect (doc('{A}')//x, doc('{B}')//x))!string()", "a1 a2 b1 b2", bFirst);
                data.Add($"((doc('{B}')//x, doc('{A}')//x) except doc('{A}')//x[1])!string()", "a2 b1 b2", bFirst);
                data.Add($"(doc('{B}')//@*, doc('{A}')//@*)/..!string()", "a1 b1", bFirst);
                data.Add($"(doc('{B}')//x/namespace::*, doc('{A}')//x/namespace::*)/..!string()", "a1 a2 b1 b2", bFirst);
                data.Add($"(doc('{B}')/r | doc('{A}')/r | <c>c</c>)!string()", "a1a2 b1b2 c", bFirst);
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Paths))]
    public async Task Keyed_documents_are_in_key_order_on_every_path(string query, string expected, bool bLoadedFirst)
    {
        var (_, engine) = TwoKeyed(bLoadedFirst);

        (await RunAsync(engine, query)).Should().Be(expected);
    }

    [Fact]
    public void Every_node_of_every_keyed_document_has_one_tree_ordinal_of_its_own_and_is_marked()
    {
        var store = new XdmDocumentStore();
        var plainBefore = store.LoadFromString("<r><x/></r>", "urn:test:plain1");
        var b = store.LoadFromString(Xml("b"), B, "b"u8);
        var a = store.LoadFromString(Xml("a"), A, "a"u8);
        var plainAfter = store.LoadFromString("<r><x/></r>", "urn:test:plain2");
        var other = new XdmDocumentStore().LoadFromString(Xml("a"), A, "a"u8);

        var keyedOrdinal = a.TreeOrdinal;
        keyedOrdinal.Should().NotBe(0UL);
        (keyedOrdinal & (1UL << 63)).Should().Be(0UL);
        b.TreeOrdinal.Should().Be(keyedOrdinal);
        var keyedNodes = store.HeldNodes.Where(n => n.Document == a.Document || n.Document == b.Document).ToList();
        keyedNodes.Should().HaveCount(2 * 7);
        keyedNodes.Should().OnlyContain(n => n.TreeOrdinal == keyedOrdinal && Marked(n) && ReferenceEquals(n.Store, store));

        // A load with no key: its own ordinal, as before, and not marked.
        new[] { plainBefore.TreeOrdinal, plainAfter.TreeOrdinal, other.TreeOrdinal }.Should().NotContain(keyedOrdinal);
        plainBefore.TreeOrdinal.Should().NotBe(plainAfter.TreeOrdinal);
        store.HeldNodes.Where(n => n.Document == plainBefore.Document || n.Document == plainAfter.Document)
            .Should().OnlyContain(n => !Marked(n));
        // Another store's keyed documents have another ordinal.
        other.TreeOrdinal.Should().NotBe(keyedOrdinal);
    }

    [Fact]
    public async Task Keys_are_compared_as_unsigned_bytes_and_a_shorter_prefix_comes_first()
    {
        var store = new XdmDocumentStore();
        // Loaded in an order that is none of the expected orders.
        store.LoadFromString("<d>hi</d>", "urn:test:hi", [0xFF]);
        store.LoadFromString("<d>ab</d>", "urn:test:ab", "ab"u8);
        store.LoadFromString("<d>empty</d>", "urn:test:empty", ReadOnlySpan<byte>.Empty);
        store.LoadFromString("<d>a</d>", "urn:test:a", "a"u8);
        store.LoadFromString("<d>lo</d>", "urn:test:lo", [0x7F]);
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);

        var result = await RunAsync(engine,
            "(doc('urn:test:hi'), doc('urn:test:lo'), doc('urn:test:ab'), doc('urn:test:a'), doc('urn:test:empty'))/d!string()");

        result.Should().Be("empty a ab lo hi");
    }

    [Fact]
    public async Task Documents_with_equal_keys_are_in_load_order_each_in_one_block()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<r><x>s1</x><x>s2</x></r>", "urn:test:s", "same"u8);
        store.LoadFromString("<r><x>t1</x><x>t2</x></r>", "urn:test:t", "same"u8);
        store.LoadFromString("<r><x>f1</x></r>", "urn:test:f", "first"u8);
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);

        (await RunAsync(engine, "(doc('urn:test:t'), doc('urn:test:s'), doc('urn:test:f'))//x!string()"))
            .Should().Be("f1 s1 s2 t1 t2");
        (await RunAsync(engine, "doc('urn:test:t')//x[1] << doc('urn:test:s')//x[2]")).Should().Be("False");
    }

    [Fact]
    public async Task The_store_keeps_a_copy_of_the_key()
    {
        var store = new XdmDocumentStore();
        var keyA = Encoding.UTF8.GetBytes("a");
        var keyB = Encoding.UTF8.GetBytes("b");
        store.LoadFromString(Xml("b"), B, keyB);
        store.LoadFromString(Xml("a"), A, keyA);
        keyA[0] = (byte)'z';
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);

        (await RunAsync(engine, $"(doc('{B}'), doc('{A}'))//x/string()")).Should().Be("a1 a2 b1 b2");
    }

    [Fact]
    public async Task Keyed_nodes_keep_their_identity_and_distinct_generate_ids()
    {
        var (_, engine) = TwoKeyed(bFirst: true);

        (await RunAsync(engine, $"count((doc('{A}')//node(), doc('{B}')//node()) | doc('{A}')//node())")).Should().Be("10");
        (await RunAsync(engine, $"doc('{A}')/r/x[1] is doc('{B}')/r/x[1]")).Should().Be("False");
        (await RunAsync(engine, $"doc('{A}')/r/x[1] is (doc('{B}'), doc('{A}'))/r/x[1][. = 'a1']")).Should().Be("True");
        var ids = (await ItemsAsync(engine, $"(doc('{A}')//node(), doc('{B}')//node(), doc('{A}')//@*, doc('{B}')//@*)!generate-id()"))
            .Cast<string>().ToList();
        ids.Should().OnlyHaveUniqueItems();
        ids.Should().HaveCount(2 * 6);
    }

    // A keyed tree, an unkeyed tree and a constructed node in one store, and a node of another
    // store: the comparison is antisymmetric and transitive, for Core's comparison and the run's.
    [Fact]
    public async Task Keyed_unkeyed_and_constructed_nodes_are_in_a_total_and_stable_order()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString(Xml("b"), B, "b"u8);
        store.LoadFromString(Xml("u"), "urn:test:u");
        store.LoadFromString(Xml("a"), A, "a"u8);
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var otherStore = new XdmDocumentStore();
        otherStore.LoadFromString(Xml("o"), "urn:test:o", "a"u8);
        var all = await NodesAsync(engine,
            $"(doc('{A}')//node(), doc('{B}')//node(), doc('urn:test:u')//node(), doc('{A}')//@*, doc('urn:test:u')//@*, "
            + $"doc('{B}')/r/namespace::*, doc('urn:test:u')/r/namespace::*, <c><d/></c>/descendant-or-self::*)");
        all.AddRange(otherStore.HeldNodes);
        var identity = new NodeIdentity(store);

        foreach (var compare in new Comparison<XdmNode>[] { XdmNode.CompareDocumentOrder, identity.Compare })
        {
            foreach (var p in all)
            {
                foreach (var q in all)
                {
                    Math.Sign(compare(p, q)).Should().Be(-Math.Sign(compare(q, p)));
                    foreach (var r in all)
                    {
                        if (compare(p, q) < 0 && compare(q, r) < 0)
                            compare(p, r).Should().BeLessThan(0);
                    }
                }
            }
        }

        var once = all.OrderBy(n => n, Comparer<XdmNode>.Create(identity.Compare)).ToList();
        var again = Enumerable.Reverse(all).OrderBy(n => n, Comparer<XdmNode>.Create(identity.Compare)).ToList();
        again.Should().Equal(once);
        // The trees in order: K was taken at the store's first keyed load (b), before u was
        // loaded, so the keyed trees come first, a before b; then u; then the other store, whose K
        // was taken after; then the constructed tree.
        string Tree(XdmNode n) => ReferenceEquals(n.Store, otherStore) ? "o"
            : (n.TreeOrdinal & (1UL << 63)) != 0 ? "c"
            : store.Documents.First(d => d.Document == n.Document).DocumentUri switch
            {
                A => "a",
                B => "b",
                _ => "u",
            };
        var trees = once.Select(Tree).ToList();
        var blocks = trees.Where((t, i) => i == 0 || trees[i - 1] != t).ToList();
        blocks.Should().Equal("a", "b", "u", "o", "c");
    }

    [Fact]
    public void The_store_gives_the_order_of_keyed_nodes_only_and_refuses_a_keyed_node_of_an_unkeyed_document()
    {
        var store = new XdmDocumentStore();
        var plain = store.LoadFromString("<r><x/></r>", "urn:test:plain");
        var a = store.LoadFromString(Xml("a"), A, "a"u8);
        var order = (IXdmDocumentOrder)store;
        var plainNodes = store.HeldNodes.Where(n => n.Document == plain.Document).ToList();

        order.TryCompareDocumentOrder(plainNodes[0], plainNodes[1], out _).Should().BeFalse();
        order.TryCompareDocumentOrder(a, a, out var same).Should().BeTrue();
        same.Should().Be(0);

        // A node with K whose document was not loaded with a key: a broken rule, not an order.
        var stray = new XdmElement
        {
            Id = new NodeId(10_000), Document = plain.Document, Namespace = NamespaceId.None, LocalName = "s",
            Attributes = [], Children = [], NamespaceDeclarations = [],
        };
        stray.TreeOrdinal = a.TreeOrdinal;
        var act = () => order.TryCompareDocumentOrder(stray, a, out _);
        act.Should().Throw<InvalidOperationException>();
    }
}
