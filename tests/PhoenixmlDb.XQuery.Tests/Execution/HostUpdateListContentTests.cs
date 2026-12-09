using System.Text;
using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// A host builds an update list itself (<see cref="PendingUpdateList"/>'s Add methods take any item)
/// and applies it. Its content is made as the update expressions make it. XQUF 3.0 §5.1 (insert) and
/// §5.3.1 (replace node): the content is evaluated "as though it were an enclosed expression in an
/// element constructor (see Rule 1e in Section 3.9.1.3)", and a document node in it "is replaced ...
/// by its children". XQuery 3.1 §3.9.1.3 rule 1e: arrays are flattened; a function item is XQTY0105;
/// "For each adjacent sequence of one or more atomic values ... a new text node is constructed
/// containing the result of casting each atomic value to a string, with a single space character
/// inserted between adjacent values." §5.3.2 (replace value of): the value is evaluated "as though it
/// were the content expression of a text node constructor" (XQuery 3.1 §3.9.3.4); "If Step 1 did not
/// construct a text node, let $string be a zero-length string." Every item that was not a node was
/// dropped with no error, and a new value was written with ToString.
/// </summary>
public class HostUpdateListContentTests
{
    private const string Uri = "urn:test:host-list";

    private static (XdmDocumentStore Store, XdmElement Root) Stored()
    {
        var store = new XdmDocumentStore();
        var doc = store.LoadFromString("<r><a>y</a></r>", Uri);
        return (store, (XdmElement)store.GetNode(doc.DocumentElement!.Value)!);
    }

    private static XdmElement A(XdmDocumentStore store, XdmElement r) => (XdmElement)store.GetNode(r.Children[0])!;

    // A node of another store: imported when it is placed.
    private static XdmElement Foreign(string xml)
    {
        var other = new XdmDocumentStore();
        var doc = other.LoadFromString(xml);
        return (XdmElement)other.GetNode(doc.DocumentElement!.Value)!;
    }

    /// <summary>The tree under <paramref name="id"/>, as text: elements, attributes as @name=value, and text.</summary>
    private static string Tree(XdmDocumentStore store, NodeId id)
    {
        var sb = new StringBuilder();
        void Walk(NodeId n)
        {
            switch (store.GetNode(n))
            {
                case XdmElement e:
                    sb.Append('<').Append(e.LocalName);
                    foreach (var at in e.Attributes)
                    {
                        if (store.GetNode(at) is XdmAttribute attribute)
                            sb.Append(" @").Append(attribute.LocalName).Append('=').Append(attribute.Value);
                    }
                    sb.Append('>');
                    foreach (var c in e.Children) Walk(c);
                    sb.Append("</").Append(e.LocalName).Append('>');
                    break;
                case XdmDocument d:
                    sb.Append("<#document>");
                    foreach (var c in d.Children) Walk(c);
                    sb.Append("</#document>");
                    break;
                case XdmText t:
                    sb.Append('[').Append(t.Value).Append(']');
                    break;
                case null:
                    sb.Append("[missing ").Append(n.Value).Append(']');
                    break;
            }
        }
        Walk(id);
        return sb.ToString();
    }

    private static string Apply(XdmDocumentStore store, PendingUpdateList pul)
    {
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

    private static string Insert(object source)
    {
        var (store, r) = Stored();
        var pul = new PendingUpdateList();
        pul.AddInsert(r, source, InsertPosition.AsLastInto);
        return Apply(store, pul) + " | " + Tree(store, r.Id);
    }

    private static string ReplaceA(object replacement)
    {
        var (store, r) = Stored();
        var pul = new PendingUpdateList();
        pul.AddReplaceNode(A(store, r), replacement);
        return Apply(store, pul) + " | " + Tree(store, r.Id);
    }

    private static string ReplaceValueOfA(object value)
    {
        var (store, r) = Stored();
        var pul = new PendingUpdateList();
        pul.AddReplaceValue(A(store, r), value);
        return Apply(store, pul) + " | " + Tree(store, r.Id);
    }

    private static async Task<string> Query(string query)
    {
        var (store, r) = Stored();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        await foreach (var _ in compiled.ExecutionPlan!.ExecuteAsync(engine.CreateContext())) { }
        return Tree(store, r.Id);
    }

    // (a) Two adjacent atomic values are one text node, with a space between them.
    [Fact]
    public void Adjacent_atomic_values_are_one_text_node()
        => Insert(new object?[] { "a", "b" }).Should().Be("applied | <r><a>[y]</a>[a b]</r>");

    // (a) The same through ApplyUpdates, with a context.
    [Fact]
    public void Adjacent_atomic_values_are_one_text_node_through_ApplyUpdates()
    {
        var (store, r) = Stored();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var pul = new PendingUpdateList();
        pul.AddInsert(r, new object?[] { "a", 1L }, InsertPosition.AsLastInto);
        PendingUpdateApplicator.ApplyUpdates(pul, engine.CreateContext());
        Tree(store, r.Id).Should().Be("<r><a>[y]</a>[a 1]</r>");
    }

    // (b) The space is inserted "even if one or both of the values is a zero-length string".
    [Fact]
    public void A_zero_length_string_still_gets_the_space()
        => Insert(new object?[] { "", "x" }).Should().Be("applied | <r><a>[y]</a>[ x]</r>");

    // (c) An atomic value, a node, an atomic value: three items.
    [Fact]
    public void Atomic_values_on_both_sides_of_a_node_are_two_text_nodes()
        => Insert(new object?[] { "a", Foreign("<m/>"), "b" }).Should().Be("applied | <r><a>[y]</a>[a]<m></m>[b]</r>");

    // (c) on the query path: the same tree.
    [Fact]
    public async Task Atomic_values_on_both_sides_of_a_node_on_the_query_path()
        => (await Query($"insert node ('a', <m/>, 'b') into doc('{Uri}')/r")).Should().Be("<r><a>[y]</a>[a]<m></m>[b]</r>");

    // (d) An array is flattened; its members join the atomic values next to it.
    [Fact]
    public void An_array_is_flattened()
        => Insert(new object?[] { "a", new List<object?> { "b", "c" } }).Should().Be("applied | <r><a>[y]</a>[a b c]</r>");

    // (e) A map is a function item: XQTY0105, and nothing changes.
    [Fact]
    public void A_map_in_an_insert_is_XQTY0105()
        => Insert(new object?[] { "a", new Dictionary<object, object?>() }).Should().Be("error XQTY0105 | <r><a>[y]</a></r>");

    // A refused list leaves no node in the store: a text node of atomic values gets an id there and
    // is registered only when it is placed (ids may then have a gap).
    [Fact]
    public void A_refused_list_registers_no_node()
    {
        var (store, r) = Stored();
        var before = store.NodeCount;
        var pul = new PendingUpdateList();
        pul.AddInsert(r, new object?[] { "a", "b" }, InsertPosition.AsLastInto);
        pul.AddInsert(r, new object?[] { "c", new Dictionary<object, object?>() }, InsertPosition.AsLastInto);
        (Apply(store, pul) + " | " + (store.NodeCount - before) + " | " + Tree(store, r.Id))
            .Should().Be("error XQTY0105 | 0 | <r><a>[y]</a></r>");
    }

    [Fact]
    public void A_map_in_a_replace_node_is_XQTY0105()
        => ReplaceA(new Dictionary<object, object?>()).Should().Be("error XQTY0105 | <r><a>[y]</a></r>");

    // (f) Replace value of with the empty sequence: a zero-length string.
    [Fact]
    public void Replace_value_of_with_the_empty_sequence_is_a_zero_length_string()
        => ReplaceValueOfA(Array.Empty<object?>()).Should().Be("applied | <r><a></a></r>");

    // Replace value of with two values: one string, the values joined with a space.
    [Fact]
    public void Replace_value_of_with_two_values_joins_them_with_a_space()
        => ReplaceValueOfA(new object?[] { 1L, "z" }).Should().Be("applied | <r><a>[1 z]</a></r>");

    // (g) Replace value of with a function item (a map): FOTY0013, and nothing changes.
    [Fact]
    public void Replace_value_of_with_a_map_is_FOTY0013()
        => ReplaceValueOfA(new Dictionary<object, object?>()).Should().Be("error FOTY0013 | <r><a>[y]</a></r>");

    // (h) A document node in a replace node is replaced by its children.
    [Fact]
    public void A_document_node_in_a_replace_node_is_its_children()
    {
        var other = new XdmDocumentStore();
        var doc = other.LoadFromString("<m>z</m>");
        ReplaceA(doc).Should().Be("applied | <r><m>[z]</m></r>");
    }

    // (h) on the query path: the same tree.
    [Fact]
    public async Task A_document_node_in_a_replace_node_on_the_query_path()
        => (await Query($"replace node doc('{Uri}')/r/a with document {{ <m>z</m> }}")).Should().Be("<r><m>[z]</m></r>");

    // (h) on the query path of a query whose store does not build nodes (a provider that only reads):
    // the content is a document node of another store. The insert expression replaces it by its
    // children before the content is copied (UpdateTargets.AsElementContent), as with a builder.
    [Fact]
    public async Task A_document_node_in_an_insert_of_a_query_with_no_builder()
    {
        var (store, r) = Stored();
        var other = new XdmDocumentStore();
        var doc = other.LoadFromString("<m>z</m>");
        var engine = new QueryEngine(nodeProvider: new ReadOnlyNodes(store));
        var compiled = engine.Compile("declare variable $t external; declare variable $d external; insert node $d into $t");
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var context = engine.CreateContext();
        context.NodeStore.Should().NotBeAssignableTo<INodeBuilder>();
        context.SetExternalVariable("t", r);
        context.SetExternalVariable("d", doc);
        await foreach (var _ in compiled.ExecutionPlan!.ExecuteAsync(context)) { }
        Tree(store, r.Id).Should().Be("<r><a>[y]</a><m>[z]</m></r>");
    }

    private sealed class ReadOnlyNodes(XdmDocumentStore store) : INodeProvider
    {
        public XdmNode? GetNode(NodeId nodeId) => store.GetNode(nodeId);
    }

    // XUTY0004: an attribute after a node that is not an attribute.
    [Fact]
    public void An_attribute_after_other_content_in_an_insert_is_XUTY0004()
    {
        var m = Foreign("<m k='1'/>");
        Insert(new object?[] { "a", m.Store!.GetNode(m.Attributes[0]) }).Should().Be("error XUTY0004 | <r><a>[y]</a></r>");
    }

    // XUTY0010: an element replaced by an attribute.
    [Fact]
    public void An_element_replaced_by_an_attribute_is_XUTY0010()
    {
        var m = Foreign("<m k='1'/>");
        ReplaceA(m.Store!.GetNode(m.Attributes[0])!).Should().Be("error XUTY0010 | <r><a>[y]</a></r>");
    }

    // XUTY0011: an attribute replaced by a node that is not an attribute.
    [Fact]
    public void An_attribute_replaced_by_an_element_is_XUTY0011()
    {
        var store = new XdmDocumentStore();
        var doc = store.LoadFromString("<r k='1'/>", Uri);
        var r = (XdmElement)store.GetNode(doc.DocumentElement!.Value)!;
        var pul = new PendingUpdateList();
        pul.AddReplaceNode(store.GetNode(r.Attributes[0])!, Foreign("<m/>"));
        (Apply(store, pul) + " | " + Tree(store, r.Id)).Should().Be("error XUTY0011 | <r @k=1></r>");
    }

    // A2 (2): content of another store whose namespace id that store does not know is refused
    // before the first write. It was refused while it was placed, after a rename had changed the tree.
    [Fact]
    public void Content_that_cannot_be_imported_is_refused_before_any_change()
    {
        var (store, r) = Stored();
        var other = new XdmDocumentStore();
        var bad = new XdmElement
        {
            Id = ((INodeBuilder)other).AllocateId(), Document = new DocumentId(0), Namespace = new NamespaceId(9_999), LocalName = "m",
            Attributes = [], Children = [], NamespaceDeclarations = [],
        };
        other.RegisterNode(bad);
        var pul = new PendingUpdateList();
        pul.AddRename(A(store, r), new QName(NamespaceId.None, "b"));
        pul.AddInsert(r, bad, InsertPosition.AsLastInto);
        (Apply(store, pul) + " | " + Tree(store, r.Id)).Should().Be("error FODC0002 | <r><a>[y]</a></r>");
    }

    // A list of nodes, as a query makes it: placed as before.
    [Fact]
    public void A_list_of_nodes_is_placed_as_before()
        => Insert(new object?[] { Foreign("<m>z</m>") }).Should().Be("applied | <r><a>[y]</a><m>[z]</m></r>");
}
