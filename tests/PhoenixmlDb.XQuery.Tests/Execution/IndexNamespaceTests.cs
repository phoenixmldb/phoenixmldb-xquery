using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using PhoenixmlDb.XQuery.Optimizer;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// The planner gives the index catalog the namespace of each step and of the attribute, and a name with a
/// namespace wildcard is not given to it. The index lookup checks each node that the index returns against
/// the path: a node that the path does not select is phx:XPDY9003, and an update with it changes nothing.
/// The rows "no namespace", "prefix" and "URI-qualified name" return the right node through the index, so the
/// check passes there; a host-built tree (Parent not set) passes too, with the parent that its store lists.
/// </summary>
public class IndexNamespaceTests
{
    private const string Xml = "<r xmlns:p=\"urn:p\"><item id=\"1\"/><p:item id=\"1\"/><s><item id=\"2\"/></s></r>";
    private const string Uri = "urn:index-names";
    private const string Ns = "declare namespace p = 'urn:p'; ";

    /// <summary>Covers the paths in its map; records each question, names written as {uri}local.</summary>
    private sealed class NamespaceCatalog(Dictionary<string, string> indexes) : IIndexCatalog
    {
        public List<string> Asked { get; } = [];
        public int OldCalls { get; private set; }

        public IndexCoverage? LookupValueIndex(ContainerId container, IReadOnlyList<string> elementPath, string attributeName, IndexPredicate predicate)
        {
            OldCalls++;
            return null;
        }

        public IndexCoverage? LookupValueIndex(ContainerId container, IReadOnlyList<IndexPathStep> elementPath, IndexPathStep attribute, IndexPredicate predicate)
        {
            var key = string.Join("/", elementPath.Select(Name)) + "@" + Name(attribute);
            Asked.Add(key);
            return indexes.TryGetValue(key, out var index) ? new IndexCoverage(index, 0.0001) : null;
        }

        private static string Name(IndexPathStep s) => s.NamespaceUri is null ? s.LocalName : "{" + s.NamespaceUri + "}" + s.LocalName;
    }

    /// <summary>Returns the nodes of the named test index for the asked id.</summary>
    private sealed class TestIndexes(XdmDocumentStore store) : IIndexLookupResolver
    {
        public int Calls { get; private set; }

        public async IAsyncEnumerable<object?> ResolveAsync(string indexName, object key, QueryExecutionContext context)
        {
            await Task.CompletedTask;
            Calls++;
            var value = ((IndexEquality)key).Value?.ToString();
            var r = Elements(store.ResolveDocument(Uri)!).Single();
            var under = indexName == "nested" ? Elements(Elements(r).Single(e => e.LocalName == "s")) : Elements(r);
            foreach (var e in under)
            {
                if (e.LocalName != "item" || (indexName == "pitem") == (e.Namespace == NamespaceId.None))
                    continue;
                var id = e.Attributes.Select(store.GetNode).OfType<XdmAttribute>().FirstOrDefault(a => a.LocalName == "id" && a.Value == value);
                if (id is null)
                    continue;
                yield return indexName == "attribute" ? id : e;
            }
        }

        private IEnumerable<XdmElement> Elements(XdmNode parent)
            => (parent is XdmDocument d ? d.Children : ((XdmElement)parent).Children).Select(store.GetNode).OfType<XdmElement>();
    }

    private static async Task<string> Run(QueryEngine engine, XdmDocumentStore store, string query, IIndexLookupResolver? resolver)
    {
        var compiled = engine.Compile(query);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(e => e.Message)));
        using var context = engine.CreateContext(initialContextItem: store.ResolveDocument(Uri));
        context.IndexLookupResolver = resolver;
        var items = new List<string>();
        try
        {
            await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
                items.Add(item?.ToString() ?? "");
        }
        catch (XQueryRuntimeException e)
        {
            return "code=" + (e.ErrorPrefix is null ? "" : e.ErrorPrefix + ":") + e.ErrorCode;
        }
        catch (PhoenixmlDb.XQuery.Functions.XQueryException e)
        {
            return "code=" + e.ErrorCode;
        }
        return string.Join(" ", items);
    }

    private static async Task<string> Measure(string query, Dictionary<string, string> indexes)
    {
        var store = new XdmDocumentStore();
        store.LoadFromString(Xml, Uri);
        var catalog = new NamespaceCatalog(indexes);
        var resolver = new TestIndexes(store);
        var engine = new QueryEngine(planOptimizer: new IndexAwareQueryPlanOptimizer(catalog), nodeProvider: store, documentResolver: store);
        var result = await Run(engine, store, query, resolver);
        return $"calls={resolver.Calls} result=[{result}] asked=[{string.Join(",", catalog.Asked)}] old={catalog.OldCalls}";
    }

    public static TheoryData<string, string, string, string> Rows() => new()
    {
        // The names that the catalog is asked for, and the index result.
        { "no namespace", "string-join(/r/item[@id = '1'] ! name(), ',')", "r/item@id=plain",
            "calls=1 result=[item] asked=[r/item@id] old=0" },
        { "prefix", Ns + "string-join(/r/p:item[@id = '1'] ! name(), ',')", "r/{urn:p}item@id=pitem",
            "calls=1 result=[p:item] asked=[r/{urn:p}item@id] old=0" },
        { "URI-qualified name", "string-join(/r/Q{urn:p}item[@id = '1'] ! name(), ',')", "r/{urn:p}item@id=pitem",
            "calls=1 result=[p:item] asked=[r/{urn:p}item@id] old=0" },
        { "default element namespace", "declare default element namespace 'urn:p'; string-join(/r/item[@id = '1'] ! name(), ',')", "",
            "calls=0 result=[] asked=[{urn:p}r/{urn:p}item@id] old=0" },
        { "attribute in a namespace", Ns + "string-join(/r/item[@p:id = '1'] ! name(), ',')", "",
            "calls=0 result=[] asked=[r/item@{urn:p}id] old=0" },
        { "element namespace wildcard", "string-join(/r/*:item[@id = '1'] ! name(), ',')", "r/item@id=plain",
            "calls=0 result=[item,p:item] asked=[] old=0" },
        { "attribute namespace wildcard", "string-join(/r/item[@*:id = '1'] ! name(), ',')", "r/item@id=plain",
            "calls=0 result=[item] asked=[] old=0" },
        // A node that the path does not select.
        { "element of another namespace", Ns + "string-join(/r/p:item[@id = '1'] ! name(), ',')", "r/{urn:p}item@id=plain",
            "calls=1 result=[code=phx:XPDY9003] asked=[r/{urn:p}item@id] old=0" },
        { "element under another parent", "string-join(/r/item[@id = '2'] ! name(), ',')", "r/item@id=nested",
            "calls=1 result=[code=phx:XPDY9003] asked=[r/item@id] old=0" },
        { "no attribute of that name", Ns + "string-join(/r/item[@p:id = '1'] ! name(), ',')", "r/item@{urn:p}id=plain",
            "calls=1 result=[code=phx:XPDY9003] asked=[r/item@{urn:p}id] old=0" },
        { "not an element", "string-join(/r/item[@id = '1'] ! name(), ',')", "r/item@id=attribute",
            "calls=1 result=[code=phx:XPDY9003] asked=[r/item@id] old=0" },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task The_catalog_gets_the_names_and_the_lookup_checks_the_nodes(string row, string query, string indexes, string expected)
    {
        Dictionary<string, string> map = indexes.Length == 0 ? [] : indexes.Split(';').Select(e => e.Split('=')).ToDictionary(p => p[0], p => p[1]);
        Assert.Equal(expected, await Measure(query, map));
        Assert.NotEmpty(row);
    }

    [Fact]
    public async Task A_delete_whose_target_the_path_does_not_select_changes_nothing()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString(Xml, Uri);
        var catalog = new NamespaceCatalog(new() { ["r/{urn:p}item@id"] = "plain" });
        var resolver = new TestIndexes(store);
        var engine = new QueryEngine(planOptimizer: new IndexAwareQueryPlanOptimizer(catalog), nodeProvider: store, documentResolver: store);
        var result = await Run(engine, store, Ns + "delete node /r/p:item[@id = '1']", resolver);
        var left = await Run(new QueryEngine(nodeProvider: store, documentResolver: store), store, "string-join(/r/* ! name(), ',')", null);
        Assert.Equal("calls=1 result=[code=phx:XPDY9003] left=[item,p:item,s]", $"calls={resolver.Calls} result=[{result}] left=[{left}]");
    }

    [Fact]
    public async Task A_lookup_that_a_host_makes_without_a_path_checks_nothing()
    {
        var lookup = new IndexLookupOperator
        {
            IndexName = "host",
            Predicate = new IndexEquality("x"),
            LookupAsync = (_, _, _) => One("value"),
        };
        using var context = new QueryExecutionContext(new ContainerId(1));
        var items = new List<object?>();
        await foreach (var item in lookup.ExecuteAsync(context))
            items.Add(item);
        Assert.Equal(new object?[] { "value" }, items);
    }

    [Fact]
    public async Task A_node_of_a_host_built_tree_passes_the_check()
    {
        // d > r (Parent d) > item id="1" (Parent not set; r lists it).
        const ulong D = 1_000_000_001, R = 1_000_000_002, I = 1_000_000_003, K = 1_000_000_004;
        var store = new InMemoryUpdatableNodeStore(2_000_000_000);
        var d = new XdmDocument
        {
            Id = new NodeId(D), Document = new DocumentId(42), Children = [new NodeId(R)], DocumentElement = new NodeId(R),
            DocumentElementLocalName = "r",
        };
        var r = new XdmElement
        {
            Id = new NodeId(R), Document = new DocumentId(42), Namespace = NamespaceId.None, LocalName = "r",
            Attributes = [], Children = [new NodeId(I)], NamespaceDeclarations = [], Parent = d.Id,
        };
        var item = new XdmElement
        {
            Id = new NodeId(I), Document = new DocumentId(42), Namespace = NamespaceId.None, LocalName = "item",
            Attributes = [new NodeId(K)], Children = [], NamespaceDeclarations = [],
        };
        var id = new XdmAttribute { Id = new NodeId(K), Document = new DocumentId(42), Namespace = NamespaceId.None, LocalName = "id", Value = "1" };
        foreach (var n in new XdmNode[] { d, r, item, id })
            store.AddNode(n);
        var catalog = new NamespaceCatalog(new() { ["r/item@id"] = "host" });
        var lookups = 0;
        var engine = new QueryEngine(planOptimizer: new IndexAwareQueryPlanOptimizer(catalog), nodeProvider: store);
        var compiled = engine.Compile("string-join(/r/item[@id = '1'] ! name(), ',')");
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(e => e.Message)));
        using var context = engine.CreateContext(initialContextItem: d);
        context.IndexLookupResolver = new OneNode(item, () => lookups++);
        var items = new List<string>();
        await foreach (var x in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(x?.ToString() ?? "");
        Assert.Equal("calls=1 result=[item] parent-set=False", $"calls={lookups} result=[{string.Join(" ", items)}] parent-set={UpdateTargets.HasParent(item)}");
    }

    [Fact]
    public async Task A_lookup_with_only_one_of_the_two_expected_names_is_an_argument_error()
    {
        var lookup = new IndexLookupOperator
        {
            IndexName = "host",
            Predicate = new IndexEquality("x"),
            LookupAsync = (_, _, _) => One("value"),
            ExpectedAttribute = new IndexPathStep(null, "id"),
        };
        using var context = new QueryExecutionContext(new ContainerId(1));
        var e = await Assert.ThrowsAsync<ArgumentException>(async () =>
        {
            await foreach (var _ in lookup.ExecuteAsync(context)) { }
        });
        Assert.Equal("ExpectedElementPath", e.ParamName);
    }

    private sealed class OneNode(XdmNode node, Action called) : IIndexLookupResolver
    {
        public async IAsyncEnumerable<object?> ResolveAsync(string indexName, object key, QueryExecutionContext context)
        {
            await Task.CompletedTask;
            called();
            yield return node;
        }
    }

    private static async IAsyncEnumerable<object?> One(object value)
    {
        await Task.CompletedTask;
        yield return value;
    }
}
