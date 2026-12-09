using PhoenixmlDb.Core;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using PhoenixmlDb.XQuery.Optimizer;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// An index catalog that knows only local names (it implements only the method without namespaces) and a
/// resolver that returns the item elements in no namespace. A query for p:item, a delete of p:item and a
/// query with a namespace wildcard give what the query gives with no index planner: the catalog is not
/// asked, and the tree of the context document is read.
/// </summary>
public class IndexNamespaceResultTests
{
    private const string Xml = "<r xmlns:p=\"urn:p\"><item id=\"1\"/><p:item id=\"1\"/></r>";
    private const string Uri = "urn:index-names";
    private const string Ns = "declare namespace p = 'urn:p'; ";

    private sealed class LocalNameCatalog : IIndexCatalog
    {
        public IndexCoverage? LookupValueIndex(ContainerId container, IReadOnlyList<string> elementPath, string attributeName, IndexPredicate predicate)
            => elementPath.SequenceEqual(["r", "item"]) && attributeName == "id" ? new IndexCoverage("ix", 0.0001) : null;
    }

    private sealed class NoNamespaceItemResolver(XdmDocumentStore store) : IIndexLookupResolver
    {
        public int Calls { get; private set; }

        public async IAsyncEnumerable<object?> ResolveAsync(string indexName, object key, QueryExecutionContext context)
        {
            await Task.CompletedTask;
            Calls++;
            var value = ((IndexEquality)key).Value?.ToString();
            var doc = store.ResolveDocument(Uri)!;
            foreach (var rootId in doc.Children)
            {
                if (store.GetNode(rootId) is not XdmElement root) continue;
                foreach (var childId in root.Children)
                {
                    if (store.GetNode(childId) is not XdmElement e || e.LocalName != "item" || e.Namespace != NamespaceId.None)
                        continue;
                    foreach (var attrId in e.Attributes)
                    {
                        if (store.GetNode(attrId) is XdmAttribute a && a.LocalName == "id" && a.Value == value)
                            yield return e;
                    }
                }
            }
        }
    }

    private static async Task<string> Run(QueryEngine engine, XdmDocumentStore store, string query, IIndexLookupResolver? resolver)
    {
        var compiled = engine.Compile(query);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(e => e.Message)));
        using var context = engine.CreateContext(initialContextItem: store.ResolveDocument(Uri));
        context.IndexLookupResolver = resolver;
        var items = new List<string>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item?.ToString() ?? "");
        return string.Join(" ", items);
    }

    private static (QueryEngine Engine, XdmDocumentStore Store, NoNamespaceItemResolver Resolver) Indexed()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString(Xml, Uri);
        var engine = new QueryEngine(planOptimizer: new IndexAwareQueryPlanOptimizer(new LocalNameCatalog()), nodeProvider: store, documentResolver: store);
        return (engine, store, new NoNamespaceItemResolver(store));
    }

    private static (QueryEngine Engine, XdmDocumentStore Store) Scanned()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString(Xml, Uri);
        return (new QueryEngine(nodeProvider: store, documentResolver: store), store);
    }

    private static async Task<(int Calls, string Index, string Scan)> Measure(string query)
    {
        var (engine, store, resolver) = Indexed();
        var index = await Run(engine, store, query, resolver);
        var (scanEngine, scanStore) = Scanned();
        var scan = await Run(scanEngine, scanStore, query, null);
        return (resolver.Calls, index, scan);
    }

    [Fact]
    public async Task A_query_for_an_element_in_a_namespace_gives_that_element()
    {
        var (calls, index, scan) = await Measure(Ns + "string-join(/r/p:item[@id = '1'] ! name(), ',')");
        Assert.Equal("calls=0 index=[p:item] scan=[p:item]", $"calls={calls} index=[{index}] scan=[{scan}]");
    }

    [Fact]
    public async Task A_delete_of_an_element_in_a_namespace_deletes_that_element()
    {
        const string delete = Ns + "delete node /r/p:item[@id = '1']";
        const string left = "string-join(/r/* ! name(), ',')";
        var (engine, store, resolver) = Indexed();
        await Run(engine, store, delete, resolver);
        var indexLeft = await Run(new QueryEngine(nodeProvider: store, documentResolver: store), store, left, null);
        var (scanEngine, scanStore) = Scanned();
        await Run(scanEngine, scanStore, delete, null);
        var scanLeft = await Run(scanEngine, scanStore, left, null);
        Assert.Equal("calls=0 index-left=[item] scan-left=[item]",
            $"calls={resolver.Calls} index-left=[{indexLeft}] scan-left=[{scanLeft}]");
    }

    [Fact]
    public async Task A_namespace_wildcard_gives_the_elements_of_every_namespace()
    {
        var (calls, index, scan) = await Measure("string-join(/r/*:item[@id = '1'] ! name(), ',')");
        Assert.Equal("calls=0 index=[item,p:item] scan=[item,p:item]", $"calls={calls} index=[{index}] scan=[{scan}]");
    }

    [Fact]
    public async Task A_query_for_an_element_in_no_namespace_gives_that_element()
    {
        var (_, index, scan) = await Measure("string-join(/r/item[@id = '1'] ! name(), ',')");
        Assert.Equal("index=[item] scan=[item]", $"index=[{index}] scan=[{scan}]");
    }
}
