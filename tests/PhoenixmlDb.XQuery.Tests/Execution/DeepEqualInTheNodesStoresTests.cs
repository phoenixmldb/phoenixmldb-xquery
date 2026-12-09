using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// fn:deep-equal reads the children, attributes and names of each node in the node's own store.
/// It read both trees in the query's store: nodes of other stores got the children of the query's
/// store with the same ids, with no store for the query they had none, and names were compared by
/// namespace id, which is a number of one store.
/// </summary>
public class DeepEqualInTheNodesStoresTests
{
    private static XdmElement Load(string xml, params string[] before)
    {
        var store = new XdmDocumentStore();
        foreach (var other in before)
            store.LoadFromString(other);
        var document = store.LoadFromString(xml);
        return (XdmElement)store.GetNode(document.DocumentElement!.Value)!;
    }

    private static async Task<string> RunAsync(QueryEngine engine, string query, XdmNode a, XdmNode b)
    {
        var compiled = engine.Compile("declare variable $a external; declare variable $b external; " + query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        using var context = engine.CreateContext();
        context.SetExternalVariable("a", a);
        context.SetExternalVariable("b", b);
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        return string.Join(" ", items.Select(i => i?.ToString()));
    }

    private static QueryEngine WithStore()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<q><s/></q>");
        return new QueryEngine(nodeProvider: store, documentResolver: store);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Trees_of_two_stores_with_other_children_are_not_deep_equal(bool queryStore)
    {
        var a = Load("<r><x/></r>");
        var b = Load("<r><y/></r>");

        (await RunAsync(queryStore ? WithStore() : new QueryEngine(), "string(deep-equal($a, $b))", a, b)).Should().Be("false");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Trees_of_two_stores_with_other_attributes_are_not_deep_equal(bool queryStore)
    {
        var a = Load("<r k='1'/>");
        var b = Load("<r k='2'/>");

        (await RunAsync(queryStore ? WithStore() : new QueryEngine(), "string(deep-equal($a, $b))", a, b)).Should().Be("false");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Names_of_one_namespace_with_other_ids_in_two_stores_are_deep_equal(bool queryStore)
    {
        // urn:one takes the first id in the store of a, so urn:p has another id there than in b.
        var a = Load("<p:r xmlns:p='urn:p' p:k='1'><p:c/></p:r>", "<x xmlns='urn:one'/>");
        var b = Load("<p:r xmlns:p='urn:p' p:k='1'><p:c/></p:r>");
        a.Namespace.Should().NotBe(b.Namespace);

        (await RunAsync(queryStore ? WithStore() : new QueryEngine(), "string(deep-equal($a, $b))", a, b)).Should().Be("true");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Names_of_two_namespaces_with_one_id_in_two_stores_are_not_deep_equal(bool queryStore)
    {
        var a = Load("<p:r xmlns:p='urn:p'/>");
        var b = Load("<p:r xmlns:p='urn:other'/>");
        a.Namespace.Should().Be(b.Namespace);

        (await RunAsync(queryStore ? WithStore() : new QueryEngine(), "string(deep-equal($a, $b))", a, b)).Should().Be("false");
    }

    [Fact]
    public async Task The_same_tree_of_two_stores_is_deep_equal()
    {
        var a = Load("<r k='1'><x>t</x></r>");
        var b = Load("<r k='1'><x>t</x></r>", "<other/>");

        (await RunAsync(WithStore(), "string(deep-equal($a, $b))", a, b)).Should().Be("true");
    }
}
