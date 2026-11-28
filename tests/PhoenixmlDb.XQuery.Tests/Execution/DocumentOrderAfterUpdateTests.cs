using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// Document order after an update. An update gives the nodes it puts into a tree new ids, higher
/// than all ids of the tree, wherever it puts them, and document order compared ids: after
/// <c>insert node &lt;h&gt;15&lt;/h&gt; after $d/r/h[1]</c>, <c>$d//h</c> gave the new node after
/// every old one, while the serialization had it in its place (XQUTS id-insert-expr-021). The
/// store now orders a tree that an update changed by a walk of the tree
/// (<see cref="IXdmDocumentOrder"/>); node ids do not change.
/// </summary>
public class DocumentOrderAfterUpdateTests
{
    private const string D = "doc('urn:test:d')";
    private const string Source = "<r><h>1</h><h>2</h><g><h>3</h></g></r>";

    private static (XdmDocumentStore Store, QueryEngine Engine) Setup(string source = Source, string uri = "urn:test:d")
    {
        var store = new XdmDocumentStore();
        store.LoadFromString(source, uri);
        return (store, new QueryEngine(nodeProvider: store, documentResolver: store));
    }

    private static async Task<string> RunAsync(QueryEngine engine, string query, object? contextItem = null)
    {
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<string>();
        await foreach (var item in engine.ExecuteAsync(compiled.ExecutionPlan!, initialContextItem: contextItem))
            items.Add(item switch
            {
                XdmNode node => node.StringValue,
                bool b => b ? "true" : "false",
                null => "",
                _ => item.ToString() ?? "",
            });
        return string.Join(",", items);
    }

    // The document read by a path, which sorts in document order, and by its children lists.
    private static async Task ShouldBeInOrder(QueryEngine engine, string expected)
    {
        (await RunAsync(engine, $"{D}//h ! string()")).Should().Be(expected);
        (await RunAsync(engine, $"{D}/descendant::h ! string()")).Should().Be(expected);
        (await RunAsync(engine, $"string-join({D}/r/descendant-or-self::*/h/string(), ',')")).Should().Be(expected);
    }

    [Theory]
    [InlineData("insert node <h>i</h> before $d/r/h[2]", "1,i,2,3")]
    [InlineData("insert node <h>i</h> after $d/r/h[1]", "1,i,2,3")]
    [InlineData("insert node <h>i</h> as first into $d/r", "i,1,2,3")]
    [InlineData("insert node <h>i</h> as last into $d/r/g", "1,2,3,i")]
    [InlineData("insert node <h>i</h> as first into $d/r/g", "1,2,i,3")]
    [InlineData("insert node (<h>i</h>, <h>j</h>) after $d/r/h[1]", "1,i,j,2,3")]
    [InlineData("insert node <h>i</h> into $d/r/h[1]", "1i,i,2,3")]
    [InlineData("replace node $d/r/h[1] with (<h>i</h>, <h>j</h>)", "i,j,2,3")]
    [InlineData("replace node $d/r/h[2] with <x><h>i</h><h>j</h></x>", "1,i,j,3")]
    public async Task A_path_after_an_insert_or_a_replace_gives_document_order(string update, string expected)
    {
        var (_, engine) = Setup();

        await RunAsync(engine, $"let $d := {D} return {update}");

        await ShouldBeInOrder(engine, expected);
    }

    // db-engine's repro: XQUTS id-insert-expr-021 on works-mod.xml, two hours after the first.
    [Fact]
    public async Task Two_nodes_inserted_after_the_first_of_two_siblings_are_between_them()
    {
        const string Works = "<works><employee name='Jane'><empnum>E1</empnum><hours>40</hours></employee>"
            + "<employee name='John'><empnum>E1</empnum><pnum>P2</pnum><hours>70</hours><hours>20</hours></employee></works>";
        var (_, engine) = Setup(Works, "urn:test:works");
        const string Employee = "doc('urn:test:works')/works[1]/employee[2]";

        await RunAsync(engine, $"let $var := {Employee}/hours[1] return insert node (<hours>15</hours>, <hours>20</hours>) after $var");

        (await RunAsync(engine, $"{Employee}//hours ! string()")).Should().Be("70,15,20,20");
        (await RunAsync(engine, $"for $c in {Employee}/* return name($c) || '=' || string($c)"))
            .Should().Be("empnum=E1,pnum=P2,hours=70,hours=15,hours=20,hours=20");
    }

    [Fact]
    public async Task Positional_predicates_count_in_document_order()
    {
        var (_, engine) = Setup();

        await RunAsync(engine, $"insert node <h>i</h> before {D}/r/h[1]");

        (await RunAsync(engine, $"string({D}/r/h[1])")).Should().Be("i");
        (await RunAsync(engine, $"string(({D}//h)[1])")).Should().Be("i");
        (await RunAsync(engine, $"string(({D}//h)[last()])")).Should().Be("3");
        (await RunAsync(engine, $"string({D}/r/h[last()])")).Should().Be("2");
        (await RunAsync(engine, $"string({D}/r/h[1]/following-sibling::h[1])")).Should().Be("1");
        (await RunAsync(engine, $"string({D}/r/h[. = '1']/preceding-sibling::h[1])")).Should().Be("i");
    }

    [Fact]
    public async Task A_union_and_node_comparisons_put_new_nodes_among_old_ones()
    {
        var (_, engine) = Setup();

        await RunAsync(engine, $"insert node <h>i</h> after {D}/r/h[1]");

        (await RunAsync(engine, $"let $r := {D}/r return ($r/g/h | $r/h[. = 'i'] | $r/h[. = '1']) ! string()")).Should().Be("1,i,3");
        (await RunAsync(engine, $"let $r := {D}/r return ($r/h[. = 'i'] << $r/h[. = '2'], $r/h[. = 'i'] >> $r/h[. = '1'], $r/h[. = 'i'] << $r/g)"))
            .Should().Be("true,true,true");
        (await RunAsync(engine, $"let $r := {D}/r return ($r/h[. = 'i'] >> $r/h[. = '2'], $r/h[. = 'i'] << $r)"))
            .Should().Be("false,false");
        (await RunAsync(engine, $"let $r := {D}/r return (($r/h intersect $r/h[. = ('2', 'i')]) ! string(), ($r/h except $r/h[. = 'i']) ! string())"))
            .Should().Be("i,2,1,2");
    }

    [Fact]
    public async Task Nodes_inside_an_inserted_tree_are_in_order_and_after_their_new_parent()
    {
        var (_, engine) = Setup();

        await RunAsync(engine, $"insert node <g><h>i</h><x><h>j</h></x><h>k</h></g> after {D}/r/h[1]");
        await ShouldBeInOrder(engine, "1,i,j,k,2,3");

        // An insert into a node an earlier update inserted.
        await RunAsync(engine, $"insert node <h>m</h> before {D}/r/g[1]/x");
        await ShouldBeInOrder(engine, "1,i,m,j,k,2,3");
    }

    [Fact]
    public async Task Each_update_is_ordered_with_the_tree_as_it_is_after_it()
    {
        var (_, engine) = Setup();

        await RunAsync(engine, $"insert node <h>i</h> before {D}/r/h[2]");
        await ShouldBeInOrder(engine, "1,i,2,3");

        await RunAsync(engine, $"insert node <h>j</h> before {D}/r/h[1]");
        await ShouldBeInOrder(engine, "j,1,i,2,3");

        await RunAsync(engine, $"delete node {D}/r/h[. = 'i']");
        await ShouldBeInOrder(engine, "j,1,2,3");

        await RunAsync(engine, $"insert node <h>k</h> after {D}/r/h[. = '1']");
        await ShouldBeInOrder(engine, "j,1,k,2,3");
    }

    // A tree an update changes twice, the second time above the first change: each is ordered
    // within the whole tree.
    [Fact]
    public async Task An_insert_into_an_element_then_before_it_is_in_document_order()
    {
        var (_, engine) = Setup();

        await RunAsync(engine, $"insert node <h>i</h> into {D}/r/h[1]");
        await ShouldBeInOrder(engine, "1i,i,2,3");

        await RunAsync(engine, $"insert node <h>j</h> before {D}/r/h[1]");
        await ShouldBeInOrder(engine, "j,1i,i,2,3");
    }

    // A node a delete took out of a changed tree is in no tree. An order computed before the
    // delete is not used after it: the node has the same place before and after a later update.
    [Fact]
    public async Task A_deleted_node_keeps_one_place_after_a_later_update()
    {
        var (_, engine) = Setup();
        await RunAsync(engine, $"insert node <h>i</h> before {D}/r/h[1]");
        await ShouldBeInOrder(engine, "i,1,2,3");
        var held = new List<XdmNode>();
        await foreach (var item in engine.ExecuteAsync(engine.Compile($"({D}/r/h[. = '2'], {D}/r/g)").ExecutionPlan!))
            held.Add((XdmNode)item!);
        var (deleted, following) = (held[0], held[1]);

        await RunAsync(engine, $"delete node {D}/r/h[. = '2']");
        var afterDelete = Math.Sign(XdmNode.CompareDocumentOrder(deleted, following));
        await RunAsync(engine, $"insert node <h>k</h> after {D}/r/h[. = '1']");
        var afterInsert = Math.Sign(XdmNode.CompareDocumentOrder(deleted, following));

        afterDelete.Should().Be(afterInsert);
        await ShouldBeInOrder(engine, "i,1,k,3");
    }

    // Constructed trees share one tree ordinal. An update of one of them does not change the order
    // of the two trees: the trees are ordered by their roots, as their ids ordered them.
    [Fact]
    public async Task An_update_of_one_constructed_tree_keeps_its_place_before_another()
    {
        var (store, engine) = Setup();

        var compiled = engine.Compile("let $t := <t><a/></t>, $u := <u><b/></u> return (insert node <x/> into $t, $t, $u)");
        compiled.Success.Should().BeTrue();
        var returned = new List<XdmNode>();
        await foreach (var item in engine.ExecuteAsync(compiled.ExecutionPlan!))
            returned.Add((XdmNode)item!);
        var t = (XdmElement)store.GetNode(returned[0].Id)!;
        var u = (XdmElement)store.GetNode(returned[1].Id)!;
        var inserted = store.GetNode(t.Children[^1])!;
        var b = store.GetNode(u.Children[0])!;

        t.Id.Value.Should().BeLessThan(u.Id.Value, "the trees were in this order before the update");
        XdmNode.CompareDocumentOrder(t, u).Should().BeNegative();
        XdmNode.CompareDocumentOrder(inserted, b).Should().BeNegative();
        XdmNode.CompareDocumentOrder(b, inserted).Should().BePositive();
    }

    [Fact]
    public async Task Inserted_attributes_are_after_their_element_and_before_its_children()
    {
        var (_, engine) = Setup();

        await RunAsync(engine, $"insert node attribute n {{ 'v' }} into {D}/r/h[1]");

        (await RunAsync(engine, $"let $h := {D}/r/h[1] return ($h/@n >> $h, $h/@n << $h/text(), $h/@n << {D}/r/h[2])"))
            .Should().Be("true,true,true");
        (await RunAsync(engine, $"let $h := {D}/r/h[1] return ($h/text() | $h/@n | $h) ! name()")).Should().Be("h,n,");
    }

    [Fact]
    public async Task The_new_text_of_a_replaced_element_content_is_in_the_element()
    {
        var (_, engine) = Setup();

        await RunAsync(engine, $"replace value of node {D}/r/h[1] with 'x'");

        (await RunAsync(engine, $"{D}//text() ! string()")).Should().Be("x,2,3");
    }

    [Fact]
    public async Task Inserted_nodes_stay_in_their_document_before_a_document_loaded_after_it()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<r><a/></r>", "urn:test:first");
        store.LoadFromString("<r><b/></r>", "urn:test:second");
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);

        await RunAsync(engine, "insert node <n/> into doc('urn:test:first')/r");

        (await RunAsync(engine, "(doc('urn:test:second')/r/b | doc('urn:test:first')/r/n | doc('urn:test:first')/r/a) ! name()"))
            .Should().Be("a,n,b");
        (await RunAsync(engine, "doc('urn:test:first')/r/n << doc('urn:test:second')/r/b")).Should().Be("true");
    }

    [Fact]
    public async Task A_copy_modify_result_is_in_document_order()
    {
        var (_, engine) = Setup();

        (await RunAsync(engine, "copy $c := <r><h>70</h><h>20</h></r> modify insert node <h>15</h> after $c/h[1] return $c//h ! string()"))
            .Should().Be("70,15,20");
        (await RunAsync(engine, $"copy $c := {D} modify (insert node <h>i</h> before $c/r/h[1], insert node <h>j</h> after $c/r/h[1]) return $c//h ! string()"))
            .Should().Be("i,1,j,2,3");
        (await RunAsync(engine, $"copy $c := {D} modify replace node $c/r/h[1] with <h>i</h> return (($c//h)[1] ! string(), $c//h[. = 'i'] << $c//h[. = '2'])"))
            .Should().Be("i,true");
        (await RunAsync(engine, "copy $a := <a><x>1</x><x>2</x></a>, $b := <b><x>3</x></b> modify (insert node <x>i</x> as first into $a, insert node <x>j</x> before $b/x) return (($a//x, $b//x) ! string(), ($b/x | $a/x) ! string())"))
            .Should().Be("i,1,2,j,3,i,1,2,j,3");
        // The source document is not changed.
        await ShouldBeInOrder(engine, "1,2,3");
    }

    [Fact]
    public async Task A_constructed_tree_an_update_changed_is_in_document_order()
    {
        var (store, engine) = Setup();

        var compiled = engine.Compile("let $e := <e><a/><b/></e> return (insert node <x/> before $e/b, $e)");
        compiled.Success.Should().BeTrue();
        XdmElement? returned = null;
        await foreach (var item in engine.ExecuteAsync(compiled.ExecutionPlan!))
            returned = item as XdmElement;
        var element = (XdmElement)store.GetNode(returned!.Id)!;

        (await RunAsync(engine, "* ! name()", element)).Should().Be("a,x,b");
        (await RunAsync(engine, "(b | x | a) ! name()", element)).Should().Be("a,x,b");
        (await RunAsync(engine, "x << b", element)).Should().Be("true");
    }

    // A tree that no update changed is compared by id: the store does not answer for it.
    [Fact]
    public async Task The_store_answers_only_for_a_changed_tree()
    {
        var (store, engine) = Setup();
        store.LoadFromString("<s><a/><b/></s>", "urn:test:other");
        var order = (object)store as IXdmDocumentOrder;
        order.Should().NotBeNull("the store gives the order of the trees an update changed");
        var other = store.ResolveDocument("urn:test:other")!;
        var a = store.GetNode(((XdmElement)store.GetNode(other.DocumentElement!.Value)!).Children[0])!;
        var b = store.GetNode(((XdmElement)store.GetNode(other.DocumentElement!.Value)!).Children[1])!;

        order!.TryCompareDocumentOrder(a, b, out _).Should().BeFalse();

        await RunAsync(engine, $"insert node <h>i</h> before {D}/r/h[1]");

        order!.TryCompareDocumentOrder(a, b, out _).Should().BeFalse();
        var d = store.ResolveDocument("urn:test:d")!;
        var r = (XdmElement)store.GetNode(d.DocumentElement!.Value)!;
        var first = store.GetNode(r.Children[0])!;
        var second = store.GetNode(r.Children[1])!;
        order!.TryCompareDocumentOrder(first, second, out var result).Should().BeTrue();
        result.Should().BeNegative();
        first.Id.Value.Should().BeGreaterThan(second.Id.Value, "the inserted node keeps the id the update gave it");
    }
}
