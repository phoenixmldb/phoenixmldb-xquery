using System.Reflection;
using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// A store that is never given a document order key orders, numbers and names its nodes as
/// PhoenixmlDb.XQuery 3.3.0 did. The expected values were taken by running this test on the
/// v3.3.0 tag. Tree ordinals come from one counter for the whole process, and other tests take
/// ordinals at the same time, so an ordinal is written as its rank among the ordinals of this
/// test (0 for the first), and a generate-id as that rank and the node's id; every other value is
/// written as it is.
/// </summary>
public class DocumentOrderParityTests
{
    private static string Xml(string name) => $"<r xmlns:p='urn:p'><x>{name}1</x><x p:at='{name}'>{name}2</x></r>";

    private static async Task<List<object?>> ItemsAsync(QueryEngine engine, string query)
    {
        var compiled = engine.Compile(query, new CompilationOptions { AllowNamespaceAxis = true });
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<object?>();
        await foreach (var item in engine.ExecuteAsync(compiled.ExecutionPlan!))
            items.Add(item);
        return items;
    }

    // Core's mark that makes CompareDocumentOrder ask the store (internal to Core).
    private static bool Marked(XdmNode node)
        => (bool)typeof(XdmNode).GetProperty("AsksStoreForOrder", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(node)!;

    [Fact]
    public async Task A_store_with_no_order_keys_orders_numbers_and_names_nodes_as_3_3_0()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString(Xml("b"), "urn:test:b");
        store.LoadFromString(Xml("a"), "urn:test:a");
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var lines = new List<string>();

        async Task Strings(string label, string query)
            => lines.Add(label + ": " + string.Join(" ", (await ItemsAsync(engine, query)).Select(i => i is XdmNode n ? n.StringValue : i?.ToString())));

        await Strings("union", "(doc('urn:test:a')//x | doc('urn:test:b')//x)!string()");
        await Strings("path", "(doc('urn:test:a'), doc('urn:test:b'))//x/string()");
        await Strings("before", "doc('urn:test:a')//x[1] << doc('urn:test:b')//x[1]");
        await Strings("after", "doc('urn:test:a')//x[1] >> doc('urn:test:b')//x[1]");
        await Strings("intersect", "((doc('urn:test:a')//x, doc('urn:test:b')//x) intersect (doc('urn:test:b')//x, doc('urn:test:a')//x))!string()");
        await Strings("except", "((doc('urn:test:a')//x, doc('urn:test:b')//x) except doc('urn:test:a')//x[1])!string()");
        await Strings("ns-parents", "(doc('urn:test:a')//x/namespace::*, doc('urn:test:b')//x/namespace::*)/..!string()");
        await Strings("ns-sorted", "(doc('urn:test:a')/r/namespace::p | doc('urn:test:b')/r/namespace::p)!string(..//x[1])");
        await Strings("attributes", "(doc('urn:test:a')//@*, doc('urn:test:b')//@*)/..!string()");
        await Strings("constructed", "(<c>c</c> | doc('urn:test:a')/r | doc('urn:test:b')/r)!(name() || '=' || string())");

        // The tree ordinals, ids and generate-ids of the nodes of both documents and of a constructed node.
        var nodes = (await ItemsAsync(engine,
            "(doc('urn:test:b')/descendant-or-self::node(), doc('urn:test:b')//@*, doc('urn:test:a')/descendant-or-self::node(), doc('urn:test:a')//@*, <c/>)"))
            .Cast<XdmNode>().ToList();
        var ids = (await ItemsAsync(engine,
            "(doc('urn:test:b')/descendant-or-self::node(), doc('urn:test:b')//@*, doc('urn:test:a')/descendant-or-self::node(), doc('urn:test:a')//@*, <c/>)!generate-id()"))
            .Cast<string>().ToList();
        var ranks = nodes.Select(n => n.TreeOrdinal).Distinct().Order().ToList();
        string Rank(ulong ordinal) => ranks.IndexOf(ordinal).ToString(System.Globalization.CultureInfo.InvariantCulture);
        for (var i = 0; i < nodes.Count - 1; i++)
        {
            // generate-id is N{ordinal}n{id} in hex; the constructed node is the last, compared below.
            ids[i].Should().Be($"N{nodes[i].TreeOrdinal:X}n{nodes[i].Id.Value:X}");
        }
        lines.Add("nodes: " + string.Join(" ", nodes.SkipLast(1).Select(n => $"{n.NodeKind}:{Rank(n.TreeOrdinal)}:{n.Id.Value}")));
        var constructed = nodes[^1];
        lines.Add("constructed-ordinal: rank " + Rank(constructed.TreeOrdinal)
            + ", construction bit " + ((constructed.TreeOrdinal & (1UL << 63)) != 0));
        lines.Add("marked: " + nodes.Count(Marked));

        // An update: a node inserted into a document, and its place in document order.
        await ItemsAsync(engine, "insert node <n>n</n> into doc('urn:test:a')/r");
        await Strings("after-insert", "(doc('urn:test:a'), doc('urn:test:b'))//*!(name() || '=' || string())");
        var inserted = (await ItemsAsync(engine, "doc('urn:test:a')/r/n")).Cast<XdmNode>().Single();
        lines.Add("inserted: construction bit " + ((inserted.TreeOrdinal & (1UL << 63)) != 0)
            + ", same ordinal as the constructed node " + (inserted.TreeOrdinal == constructed.TreeOrdinal)
            + ", marked " + Marked(inserted));

        string.Join("\n", lines).Should().Be(string.Join("\n",
            "union: b1 b2 a1 a2",
            "path: b1 b2 a1 a2",
            "before: False",
            "after: True",
            "intersect: b1 b2 a1 a2",
            "except: b1 b2 a2",
            "ns-parents: b1 b2 a1 a2",
            "ns-sorted: b1 a1",
            "attributes: b2 a2",
            "constructed: r=b1b2 r=a1a2 c=c",
            "nodes: Document:0:1 Element:0:2 Element:0:3 Text:0:4 Element:0:5 Text:0:7 Attribute:0:6 Document:1:9 Element:1:10 Element:1:11 Text:1:12 Element:1:13 Text:1:15 Attribute:1:14",
            "constructed-ordinal: rank 2, construction bit True",
            "marked: 0",
            "after-insert: r=b1b2 x=b1 x=b2 r=a1a2n x=a1 x=a2 n=n",
            "inserted: construction bit True, same ordinal as the constructed node True, marked False"));
    }
}
