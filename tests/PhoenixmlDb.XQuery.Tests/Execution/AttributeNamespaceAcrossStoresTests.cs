using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// An attribute of another store that a constructor, an insert or a replace expression copies
/// keeps its name: its namespace id has a meaning only in its own store, so the copy takes the id
/// that the query's store gives the URI. Elements were imported, attributes kept the id.
/// </summary>
public class AttributeNamespaceAcrossStoresTests
{
    private const string LocalUri = "urn:test:local";
    private const string ForeignUri = "urn:test:foreign";
    private const string Prolog = "declare namespace p = 'urn:p'; declare namespace s = 'urn:s'; "
        + "declare variable $f external; declare variable $l external; ";
    private const string Names = " ! (namespace-uri(.) || '=' || .)";

    // urn:p of the foreign store and urn:s of the query's store have one id, and urn:p has
    // another id in the query's store.
    private static (XdmDocumentStore Query, XdmDocument Local, XdmDocumentStore ForeignStore, XdmDocument Foreign) Stores()
    {
        var foreignStore = new XdmDocumentStore();
        foreignStore.LoadFromString("<x xmlns='urn:one'/>");
        var foreign = foreignStore.LoadFromString(
            "<r xmlns:p='urn:p' p:k='1' xml:lang='en' xml:space='preserve' plain='0'><e a='0'/></r>", ForeignUri);

        var query = new XdmDocumentStore();
        query.LoadFromString("<y xmlns='urn:two'/>");
        var local = query.LoadFromString("<r xmlns:s='urn:s' xmlns:p='urn:p' s:k='2' p:k='3'><e a='0'/></r>", LocalUri);
        return (query, local, foreignStore, foreign);
    }

    private static async Task<List<object?>> RunAsync(XdmDocumentStore store, string query, params (string Name, object? Value)[] bindings)
    {
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compilation = engine.Compile(query);
        compilation.Success.Should().BeTrue(string.Join("; ", compilation.Errors.Select(e => e.Message)));
        var context = engine.CreateContext();
        foreach (var (name, value) in bindings)
            context.SetExternalVariable(name, value);
        var results = new List<object?>();
        await foreach (var item in compilation.ExecutionPlan!.ExecuteAsync(context))
            results.Add(item);
        return results;
    }

    private static async Task<string> TextAsync(XdmDocumentStore store, string query, params (string Name, object? Value)[] bindings)
        => string.Concat((await RunAsync(store, query, bindings)).Select(i => i?.ToString()));

    [Fact]
    public async Task The_two_stores_use_one_id_for_two_namespaces()
    {
        var (query, local, _, foreign) = Stores();
        var attributes = await RunAsync(query, Prolog + "$f/r/@p:k, $l/r/@s:k, $l/r/@p:k", ("f", foreign), ("l", local));
        var ids = attributes.Cast<XdmAttribute>().Select(a => a.Namespace).ToList();
        ids[0].Should().Be(ids[1]);
        ids[0].Should().NotBe(ids[2]);
    }

    [Theory]
    [InlineData("string-join(<w>{$f/r/@p:k}</w>/@*" + Names + ", '|')", "urn:p=1")]
    [InlineData("string-join(<w>{[$f/r/@p:k]}</w>/@*" + Names + ", '|')", "urn:p=1")]
    [InlineData("string-join(element w {$f/r/@p:k}/@*" + Names + ", '|')", "urn:p=1")]
    [InlineData("string-join(<w>{$f/r/@xml:lang}</w>/@*" + Names + ", '|')", "http://www.w3.org/XML/1998/namespace=en")]
    [InlineData("string-join(<w>{$f/r/@xml:space}</w>/@*" + Names + ", '|')", "http://www.w3.org/XML/1998/namespace=preserve")]
    [InlineData("string-join(<w>{$f/r/@plain}</w>/@*" + Names + ", '|')", "=0")]
    [InlineData("string(namespace-uri-for-prefix('p', <w>{$f/r/@p:k}</w>))", "urn:p")]
    // Two names with one id are not duplicates; one name with two ids is
    [InlineData("string-join(<w>{$f/r/@p:k, $l/r/@s:k}</w>/@*" + Names + ", '|')", "urn:p=1|urn:s=2")]
    [InlineData("try { string(count(<w>{$f/r/@p:k, $l/r/@p:k}</w>/@*)) } catch * { local-name-from-QName($err:code) }", "XQDY0025")]
    public async Task A_constructor_keeps_the_name_of_the_attribute(string expression, string expected)
    {
        var (query, local, _, foreign) = Stores();
        (await TextAsync(query, Prolog + expression, ("f", foreign), ("l", local))).Should().Be(expected);
    }

    [Theory]
    [InlineData("insert node $f/r/@p:k into $l/r/e", "=0|urn:p=1")]
    [InlineData("replace node $l/r/e/@a with $f/r/@p:k", "urn:p=1")]
    public async Task An_update_of_the_query_s_store_keeps_the_name(string update, string expected)
    {
        var (query, local, _, foreign) = Stores();
        await RunAsync(query, Prolog + update, ("f", foreign), ("l", local));
        (await TextAsync(query, $"string-join(doc('{LocalUri}')/r/e/@*{Names}, '|')")).Should().Be(expected);
    }

    [Theory]
    [InlineData("insert node $f/r/@p:k into $f/r/e", "=0|urn:p=1")]
    [InlineData("replace node $f/r/e/@a with $f/r/@p:k", "urn:p=1")]
    public async Task An_update_of_another_store_keeps_the_name(string update, string expected)
    {
        var (query, local, foreignStore, foreign) = Stores();
        await RunAsync(query, Prolog + update, ("f", foreign), ("l", local));
        (await TextAsync(foreignStore, $"string-join(doc('{ForeignUri}')/r/e/@*{Names}, '|')")).Should().Be(expected);
    }

    [Theory]
    [InlineData("<w>{$f}</w>")]
    [InlineData("<w>{[$f]}</w>")]
    [InlineData("insert node $f into $l/r/e")]
    public async Task A_namespace_id_that_the_attribute_s_store_does_not_know_is_FODC0002(string expression)
    {
        var (query, local, _, _) = Stores();
        var attribute = new XdmAttribute
        {
            Id = new NodeId(1), Document = new DocumentId(9), Namespace = new NamespaceId(777),
            LocalName = "k", Prefix = "z", Value = "1",
        };
        attribute.AttachStore(new StoreThatKnowsNoIds());

        var act = () => RunAsync(query, Prolog + expression, ("f", attribute), ("l", local));

        (await act.Should().ThrowAsync<XQueryRuntimeException>()).Which.ErrorCode.Should().Be("FODC0002");
        (await TextAsync(query, $"string-join(doc('{LocalUri}')/r/e/@*{Names}, '|')")).Should().Be("=0", "the target's attributes are unchanged");
    }

    private sealed class StoreThatKnowsNoIds : IXdmNodeStore
    {
        public XdmNode? GetNode(NodeId id) => null;

        public string? GetNamespaceUri(NamespaceId id) => null;

        public bool TryGetNamespaceId(string uri, out NamespaceId id)
        {
            id = NamespaceId.None;
            return false;
        }
    }
}
