using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The checks of attribute names and namespace bindings in updates (XUDY0021, XUDY0023, XUDY0024)
/// read the name of an attribute, and the element that holds a node, by one rule: from the node's
/// own store, or, for a node no store holds (a copy of a copy modify expression), from the
/// context's stores. They read the node's store alone: a copy's attribute had no namespace, a
/// copy's element had no attributes, and a copy had no parent.
/// </summary>
public class UpdateAttributeNameRuleTests
{
    private const string Doc = "urn:test:names";

    private static (XdmDocumentStore Store, QueryEngine Engine) Setup(string xml = "<r><a k='1'/><b/></r>")
    {
        var store = new XdmDocumentStore();
        store.LoadFromString(xml, Doc);
        return (store, new QueryEngine(nodeProvider: store, documentResolver: store));
    }

    private static async Task<List<object?>> ItemsAsync(QueryEngine engine, string query)
    {
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<object?>();
        await foreach (var item in engine.ExecuteAsync(compiled.ExecutionPlan!))
            items.Add(item);
        return items;
    }

    private static async Task<string> RunAsync(QueryEngine engine, string query)
        => string.Join(" ", (await ItemsAsync(engine, query)).Select(i => i?.ToString()));

    private static async Task<string?> ErrorOfAsync(QueryEngine engine, string query)
    {
        try
        {
            await ItemsAsync(engine, query);
            return null;
        }
        catch (XQueryRuntimeException e)
        {
            return e.ErrorCode;
        }
    }

    private static Task<string> Serialized(QueryEngine engine)
        => RunAsync(engine, $"serialize(doc('{Doc}'))");

    // The attributes of $c/b: name=namespace URI.
    private const string NamesOfB = "string-join($c/b/@*!(name() || '=' || namespace-uri()), ' ')";

    // ---- the copy of a copy modify expression ----

    [Fact]
    public async Task An_attribute_of_the_copy_is_inserted_with_a_prefix_its_new_element_binds_to_its_uri()
    {
        var (_, engine) = Setup();

        (await RunAsync(engine,
            $"copy $c := <r xmlns:p='urn:p'><a p:k='1'/><b/></r> modify insert node $c/a/@* into $c/b return {NamesOfB}"))
            .Should().Be("p:k=urn:p");
    }

    [Fact]
    public async Task An_attribute_of_the_copy_replaces_one_with_a_prefix_its_element_binds_to_its_uri()
    {
        var (_, engine) = Setup();

        (await RunAsync(engine,
            $"copy $c := <r xmlns:p='urn:p'><a p:k='1'/><b p:j='2'/></r> modify replace node $c/b/@* with $c/a/@* return {NamesOfB}"))
            .Should().Be("p:k=urn:p");
    }

    [Fact]
    public async Task Two_attributes_of_the_copy_with_one_local_name_in_two_namespaces_are_both_inserted()
    {
        var (_, engine) = Setup();

        (await RunAsync(engine,
            "copy $c := <r xmlns:p='urn:1' xmlns:q='urn:2'><a p:k='1' q:k='2'/><b/></r> "
            + $"modify insert node $c/a/@* into $c/b return {NamesOfB}"))
            .Should().Be("p:k=urn:1 q:k=urn:2");
    }

    [Fact]
    public async Task An_attribute_inserted_into_a_copy_with_the_name_of_one_it_has_is_XUDY0021()
    {
        var (_, engine) = Setup();

        (await ErrorOfAsync(engine,
            "copy $c := <r><a k='1'/><b k='2'/></r> modify insert node $c/a/@k into $c/b return $c"))
            .Should().Be("XUDY0021");
    }

    [Fact]
    public async Task An_attribute_inserted_next_to_a_child_of_a_copy_is_checked_against_the_attributes_of_its_parent()
    {
        var (_, engine) = Setup();

        (await ErrorOfAsync(engine,
            "copy $c := <r><b k='2'><x/></b><a k='1'/></r> modify insert node $c/a/@k before $c/b/x return $c"))
            .Should().Be("XUDY0021");
    }

    [Fact]
    public async Task Two_inserts_into_a_copy_that_bind_one_prefix_to_two_uris_are_XUDY0024()
    {
        var (_, engine) = Setup();

        (await ErrorOfAsync(engine,
            "copy $c := <r><a xmlns:p='urn:1' p:k='1'/><d xmlns:p='urn:2' p:j='2'/><b/></r> "
            + "modify (insert node $c/a/@* into $c/b, insert node $c/d/@* into $c/b) return $c"))
            .Should().Be("XUDY0024");
    }

    // ---- an attribute in no namespace, by each route (the same before and after the rule) ----

    [Fact]
    public async Task An_attribute_in_no_namespace_of_a_stored_document_is_inserted()
    {
        var (_, engine) = Setup();

        await ItemsAsync(engine, $"insert node doc('{Doc}')/r/a/@k into doc('{Doc}')/r/b");

        (await Serialized(engine)).Should().Be("<r><a k=\"1\"/><b k=\"1\"/></r>");
    }

    [Fact]
    public async Task An_attribute_in_no_namespace_of_the_copy_is_inserted()
    {
        var (_, engine) = Setup();

        (await RunAsync(engine,
            $"copy $c := <r><a k='1'/><b j='2'/></r> modify insert node $c/a/@k into $c/b return {NamesOfB}"))
            .Should().Be("j= k=");
    }

    [Fact]
    public async Task An_attribute_in_no_namespace_that_no_store_holds_is_inserted()
    {
        var (_, engine) = Setup();
        var b = (XdmElement)(await ItemsAsync(engine, $"doc('{Doc}')/r/b"))[0]!;
        var k = Attribute(NamespaceId.None, null, "j", new NodeId(1_000_001));
        var pul = new PendingUpdateList();
        pul.AddInsert(b, k, InsertPosition.Into);
        using var context = engine.CreateContext();

        PendingUpdateApplicator.ApplyUpdates(pul, context);

        (await Serialized(engine)).Should().Be("<r><a k=\"1\"/><b j=\"v\"/></r>");
    }

    // ---- elements that no store holds, and ids that no store knows ----

    [Fact]
    public void Elements_of_two_trees_that_no_store_holds_are_checked_apart_when_their_ids_are_equal()
    {
        // No store: the checks run, then the list is refused as a whole (phx:XUDY9001), as for any
        // target the query cannot update.
        var engine = new QueryEngine();
        var pul = new PendingUpdateList();
        foreach (var tree in new[] { 1UL, 2UL })
        {
            var owner = new XdmElement
            {
                Id = new NodeId(7),
                Document = new DocumentId(tree),
                Namespace = NamespaceId.None,
                LocalName = "e",
                Attributes = [],
                Children = [],
                NamespaceDeclarations = [],
            };
            pul.AddInsert(owner, Attribute(NamespaceId.None, null, "k", new NodeId(100 + tree)), InsertPosition.Into);
        }
        using var context = engine.CreateContext();

        string? code = null;
        try
        {
            PendingUpdateApplicator.ApplyUpdates(pul, context);
        }
        catch (XQueryRuntimeException e)
        {
            code = e.ErrorCode;
        }

        code.Should().NotBe("XUDY0021", "each element gets one attribute k");
    }

    [Fact]
    public async Task A_namespace_id_with_no_uri_is_FODC0002_before_anything_changes()
    {
        var (_, engine) = Setup();
        var b = (XdmElement)(await ItemsAsync(engine, $"doc('{Doc}')/r/b"))[0]!;
        var pul = new PendingUpdateList();
        pul.AddInsert(b, Attribute(new NamespaceId(987_654), "z", "k", new NodeId(1_000_002)), InsertPosition.Into);
        using var context = engine.CreateContext();

        var act = () => PendingUpdateApplicator.ApplyUpdates(pul, context);

        act.Should().Throw<XQueryRuntimeException>().Which.ErrorCode.Should().Be("FODC0002");
        (await Serialized(engine)).Should().Be("<r><a k=\"1\"/><b/></r>");
        pul.Primitives.Should().HaveCount(1);
    }

    // ---- the errors that stay ----

    [Fact]
    public async Task A_prefix_bound_to_another_uri_on_the_element_is_still_XUDY0023()
    {
        var (_, engine) = Setup();

        (await ErrorOfAsync(engine,
            "copy $c := <r xmlns:p='urn:p'><b/></r> modify insert node attribute { QName('urn:other', 'p:k') } { '1' } into $c/b return $c"))
            .Should().Be("XUDY0023");
    }

    [Fact]
    public async Task A_second_attribute_of_one_name_on_a_stored_element_is_still_XUDY0021()
    {
        var (_, engine) = Setup();

        (await ErrorOfAsync(engine, $"insert node attribute k {{ '2' }} into doc('{Doc}')/r/a")).Should().Be("XUDY0021");
        (await Serialized(engine)).Should().Be("<r><a k=\"1\"/><b/></r>");
    }

    [Fact]
    public async Task Two_attributes_that_bind_one_prefix_to_two_uris_are_still_XUDY0024()
    {
        var (_, engine) = Setup();

        (await ErrorOfAsync(engine,
            "insert node (attribute { QName('urn:1', 'p:x') } { '1' }, attribute { QName('urn:2', 'p:y') } { '2' }) "
            + $"into doc('{Doc}')/r/b"))
            .Should().Be("XUDY0024");
    }

    private static XdmAttribute Attribute(NamespaceId ns, string? prefix, string local, NodeId id) => new()
    {
        Id = id,
        Document = new DocumentId(0),
        Namespace = ns,
        Prefix = prefix,
        LocalName = local,
        Value = "v",
    };
}
