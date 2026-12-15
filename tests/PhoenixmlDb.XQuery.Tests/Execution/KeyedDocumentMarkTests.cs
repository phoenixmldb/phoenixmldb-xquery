using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;
using static PhoenixmlDb.XQuery.Tests.Execution.KeyedDocumentOrderTests;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The rule that keeps the order of keyed documents total: every node object with the
/// keyed tree ordinal K and the store as its store is marked, so Core asks the store for its order.
/// An unmarked node with K is compared by id with another unmarked one, and by key with a marked
/// one, and the comparisons can form a cycle. The nodes with K are (a) the parsed nodes of keyed
/// loads, (b) the nodes an update puts into a keyed tree, (c) the namespace nodes of the namespace
/// axis, (d) the node objects that replace a node when an update changes it, and (e) the copies of
/// XsdSchemaProvider, when they keep the ordinal of a keyed node.
/// </summary>
public class KeyedDocumentMarkTests
{
    private const string Vns = "urn:test:v";

    // r has element-only content, so validating it drops the whitespace between its children, and
    // XsdSchemaProvider copies r to do it (it keeps the ordinal of what it copies).
    private const string Xsd = """
        <xs:schema xmlns:xs="http://www.w3.org/2001/XMLSchema" targetNamespace="urn:test:v" elementFormDefault="qualified">
          <xs:element name="r"><xs:complexType><xs:sequence>
            <xs:element name="x" type="xs:string" maxOccurs="unbounded"/>
          </xs:sequence></xs:complexType></xs:element>
        </xs:schema>
        """;

    private static ulong KeyedOrdinal(XdmDocumentStore store)
        => store.Documents.First(d => d.DocumentUri == A).TreeOrdinal;

    // Two namespace nodes of two keyed documents, neither marked, were compared by their ids
    // (load order); each compared with the other document's elements by key.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Namespace_nodes_of_two_keyed_documents_are_in_key_order(bool bLoadedFirst)
    {
        var (_, engine) = TwoKeyed(bLoadedFirst);

        (await RunAsync(engine, $"(doc('{B}')/r/namespace::p | doc('{A}')/r/namespace::p)!string(..//x[1])")).Should().Be("a1 b1");
        (await RunAsync(engine, $"doc('{A}')/r/namespace::p << doc('{B}')/r/namespace::p")).Should().Be("True");
    }

    [Fact]
    public async Task A_node_inserted_into_a_keyed_document_takes_its_ordinal_and_place_and_is_marked()
    {
        var (store, engine) = TwoKeyed(bFirst: true);
        var k = KeyedOrdinal(store);

        await ItemsAsync(engine, $"insert node <n m='1'>n<o/></n> into doc('{A}')/r");

        (await RunAsync(engine, $"(doc('{B}'), doc('{A}'))//*!name()")).Should().Be("r x x n o r x x");
        (await RunAsync(engine, $"doc('{A}')/r/n << doc('{B}')/r")).Should().Be("True");
        var inserted = await NodesAsync(engine, $"doc('{A}')/r/n/(., @m, node(), o/node())");
        inserted.Should().HaveCount(4);
        inserted.Should().OnlyContain(n => n.TreeOrdinal == k && Marked(n));
    }

    [Fact]
    public async Task A_copy_of_another_keyed_document_inserted_into_a_keyed_document_is_in_the_document_it_was_put_into()
    {
        var (_, engine) = TwoKeyed(bFirst: true);

        await ItemsAsync(engine, $"insert node doc('{B}')/r/x[1] into doc('{A}')/r");

        (await RunAsync(engine, $"(doc('{B}'), doc('{A}'))//x!string()")).Should().Be("a1 a2 b1 b1 b2");
        (await RunAsync(engine, $"doc('{A}')/r/x[3] << doc('{B}')/r/x[1]")).Should().Be("True");
        (await RunAsync(engine, $"(doc('{A}')/r/x[3]/namespace::p, doc('{B}')/r/x[1]/namespace::p)/..!string()"))
            .Should().Be("b1 b1");
        (await RunAsync(engine, $"doc('{A}')/r/x[3]/namespace::p << doc('{B}')/r")).Should().Be("True");
    }

    [Fact]
    public async Task Attributes_and_text_that_an_update_adds_to_a_keyed_document_take_its_ordinal_and_are_marked()
    {
        var (store, engine) = TwoKeyed(bFirst: true);
        var k = KeyedOrdinal(store);

        await ItemsAsync(engine, $"insert node attribute q {{ 'v' }} into doc('{A}')/r/x[2], replace value of node doc('{A}')/r/x[1] with 'z'");

        var added = await NodesAsync(engine, $"(doc('{A}')/r/x[2]/@q, doc('{A}')/r/x[1]/text())");
        added.Should().HaveCount(2);
        added.Should().OnlyContain(n => n.TreeOrdinal == k && Marked(n));
        (await RunAsync(engine, $"(doc('{B}'), doc('{A}'))//@*!string()")).Should().Be("a v b");
    }

    [Fact]
    public async Task Namespace_nodes_and_replaced_nodes_of_a_keyed_document_are_marked()
    {
        var (store, engine) = TwoKeyed(bFirst: true);
        var k = KeyedOrdinal(store);

        var namespaces = await NodesAsync(engine, $"(doc('{A}')//*, doc('{B}')//*)/namespace::*");
        namespaces.Should().NotBeEmpty();
        namespaces.Should().OnlyContain(n => n.TreeOrdinal == k && Marked(n));

        await ItemsAsync(engine, $"rename node doc('{A}')/r/x[1] as 'y', replace value of node doc('{B}')//@*[1] with 'w'");

        var replaced = await NodesAsync(engine, $"(doc('{A}')/r/y, doc('{B}')//@*)");
        replaced.Should().HaveCount(2);
        replaced.Should().OnlyContain(n => n.TreeOrdinal == k && Marked(n));
        // The store's rule: every node it holds with K is marked.
        store.HeldNodes.Where(n => n.TreeOrdinal == k).Should().OnlyContain(n => Marked(n));
    }

    [Fact]
    public async Task A_node_inserted_into_a_document_loaded_without_a_key_is_ordered_as_before()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString(Xml("b"), B, "b"u8);
        var plain = store.LoadFromString(Xml("u"), "urn:test:u");
        store.LoadFromString(Xml("a"), A, "a"u8);
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);

        await ItemsAsync(engine, "insert node <n/> into doc('urn:test:u')/r");

        var n = (await NodesAsync(engine, "doc('urn:test:u')/r/n")).Single();
        (n.TreeOrdinal & (1UL << 63)).Should().NotBe(0UL);
        Marked(n).Should().BeFalse();
        (await RunAsync(engine, $"(doc('urn:test:u'), doc('{B}'), doc('{A}'))//*!name()")).Should().Be("r x x r x x r x x n");
        plain.TreeOrdinal.Should().NotBe(KeyedOrdinal(store));
    }

    // (e): XsdSchemaProvider copies the elements of an annotating parse (XsdSchemaProvider.cs,
    // WithoutWhitespaceInElementOnlyContent and WithoutInjectedType) with the ordinal of the
    // element it copies. That element is a node of a new parse of the serialized node, never the
    // keyed node: the parse gives it ordinal 0, and the store gives the copy its construction
    // epoch when it is registered. So a validated copy of a keyed node does not have K.
    [Fact]
    public async Task A_validated_copy_of_a_keyed_node_does_not_have_the_keyed_ordinal()
    {
        var (store, engine) = Validating();

        var copies = await NodesAsync(engine, $"import schema namespace v = '{Vns}'; (validate {{ doc('{Vns}') }})/descendant-or-self::node()");

        copies.Should().NotBeEmpty();
        copies.Should().OnlyContain(n => n.TreeOrdinal != KeyedOrdinal(store) && !Marked(n));
        (await RunAsync(engine, $"import schema namespace v = '{Vns}'; count((validate {{ doc('{Vns}') }})/*:r/node())")).Should().Be("2");
    }

    private static (XdmDocumentStore Store, QueryEngine Engine) Validating()
    {
        var schemas = new XsdSchemaProvider();
        schemas.AddFromString(Vns, Xsd);
        var store = new XdmDocumentStore();
        store.LoadFromString(Xml("b"), B, "b"u8);
        store.LoadFromString($"<r xmlns='{Vns}'>\n  <x>v1</x>\n  <x>v2</x>\n</r>", Vns, "v"u8);
        store.LoadFromString(Xml("a"), A, "a"u8);
        return (store, new QueryEngine(nodeProvider: store, documentResolver: store, schemaProvider: schemas));
    }

    /// <summary>
    /// Nodes of all five kinds from three keyed documents loaded in an order that is not the key
    /// order, sorted many times from shuffled lists with Core's comparison and the run's. A node
    /// with K that is not marked makes a cycle: the sort then gives different orders for different
    /// inputs, or throws.
    /// </summary>
    [Fact]
    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5394:Do not use insecure randomness",
        Justification = "A seeded shuffle of test input, not security.")]
    public async Task Nodes_of_every_kind_with_the_keyed_ordinal_sort_to_one_order_from_any_input()
    {
        var (store, engine) = Validating();
        var k = KeyedOrdinal(store);
        var before = await NodesAsync(engine, $"(doc('{A}')/r/x[2], doc('{B}')/r/x[2], doc('{B}')//@*)");
        var queryPrefix = $"import schema namespace v = '{Vns}'; ";

        // (b) inserted nodes and (d) replaced nodes in both keyed documents a and b.
        await ItemsAsync(engine,
            $"insert node <n>na</n> into doc('{A}')/r, insert node <n>nb</n> into doc('{B}')/r, "
            + $"rename node doc('{A}')/r/x[2] as 'y', rename node doc('{B}')/r/x[2] as 'y', "
            + $"replace value of node doc('{B}')//@*[1] with 'w'");

        var nodes = new List<XdmNode>();
        // (a) parsed nodes, (b), (d), and the attributes.
        nodes.AddRange(await NodesAsync(engine, $"(doc('{A}'), doc('{B}'), doc('{Vns}'))/descendant-or-self::node()"));
        nodes.AddRange(await NodesAsync(engine, $"(doc('{A}'), doc('{B}'))//@*"));
        // (c) namespace nodes of every element of the three documents.
        nodes.AddRange(await NodesAsync(engine, $"(doc('{A}'), doc('{B}'), doc('{Vns}'))//*/namespace::*"));
        // The node objects the updates replaced, which the store no longer holds.
        nodes.AddRange(before);
        // (e) a validated copy of the keyed document v.
        nodes.AddRange(await NodesAsync(engine, $"{queryPrefix}(validate {{ doc('{Vns}') }})/descendant-or-self::node()"));

        nodes.Count(n => n.TreeOrdinal == k).Should().BeGreaterThan(40);
        var identity = new NodeIdentity(store);

        foreach (var compare in new Comparison<XdmNode>[] { XdmNode.CompareDocumentOrder, identity.Compare })
        {
            // The sort first: a cycle shows as an exception or as different orders for different inputs.
            List<XdmNode>? first = null;
            var random = new Random(172);
            for (var round = 0; round < 200; round++)
            {
                var shuffled = nodes.OrderBy(_ => random.Next()).ToList();
                var sort = () => shuffled.Sort(compare);
                sort.Should().NotThrow();
                if (first is null)
                    first = shuffled;
                else
                    shuffled.Select(n => (n.TreeOrdinal, n.Id)).Should().Equal(first.Select(n => (n.TreeOrdinal, n.Id)));
            }

            // Then every pair and triple: antisymmetric and transitive.
            foreach (var p in nodes)
            {
                foreach (var q in nodes)
                {
                    var pq = compare(p, q);
                    Math.Sign(pq).Should().Be(-Math.Sign(compare(q, p)));
                    if (pq >= 0)
                        continue;
                    foreach (var r in nodes)
                    {
                        if (compare(q, r) < 0)
                            compare(p, r).Should().BeLessThan(0);
                    }
                }
            }

            // Key order: the nodes of a, then b, then v, then the constructed and validated nodes.
            var keyedText = first!.Where(n => n.TreeOrdinal == k && n is XdmText).Select(n => n.StringValue).ToList();
            keyedText.Should().Equal("a1", "a2", "na", "b1", "b2", "nb", "\n  ", "v1", "\n  ", "v2", "\n");
        }
        nodes.Where(n => n.TreeOrdinal == k).Should().OnlyContain(n => Marked(n));
    }
}
