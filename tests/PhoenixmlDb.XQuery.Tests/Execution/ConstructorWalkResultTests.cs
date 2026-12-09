using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// Constructors give the same results for ordinary trees: the string value of a constructed element, the types
/// of copied nodes (construction mode strip), and the namespaces of copied elements (copy-namespaces).
/// </summary>
public class ConstructorWalkResultTests
{
    private const string Inherit = "declare copy-namespaces preserve, inherit; ";
    private const string NoPreserve = "declare copy-namespaces no-preserve, inherit; ";

    public static TheoryData<string, string> Rows() => new()
    {
        // String values.
        { "string(<a>x<b>y<c/>z</b>w</a>)", "xyzw" },
        { "string(<a>1<!--c-->2<?p q?>3</a>)", "123" },
        { "string(<a><b/><c>t</c><d><e>u</e>v</d></a>)", "tuv" },
        { "string(<a>{<b>p<c>q</c></b>}r</a>)", "pqr" },
        { "string(string-length(string(<a>{(1 to 3) ! <b>{.}</b>}</a>)))", "3" },
        // Types of copied nodes.
        { "string(<r>{<a><b>1</b></a>}</r>/a/b instance of element(*, xs:untyped))", "true" },
        { "string(data(<r>{<a x=\"1\"/>/@x}</r>/@x) instance of xs:untypedAtomic)", "true" },
        { "serialize(<r>{<a><!--c--><?p q?>t</a>}</r>)", "<r><a><!--c--><?p q?>t</a></r>" },
        // Inherited namespaces.
        { Inherit + "string-join(sort(in-scope-prefixes(<p xmlns:n=\"u\">{<c><d/></c>}</p>/c/d)), ' ')", "n xml" },
        { Inherit + "string(namespace-uri-for-prefix('n', <p xmlns:n=\"u\">{<c xmlns:n=\"v\"><d/></c>}</p>/c/d))", "v" },
        // Unused namespaces.
        { NoPreserve + "serialize(<p>{<c xmlns:u=\"U\" xmlns:v=\"V\"><v:d/></c>}</p>)", "<p><c xmlns:v=\"V\"><v:d/></c></p>" },
        { NoPreserve + "serialize(<p>{<c xmlns:a=\"A\" xmlns:b=\"B\" a:x=\"1\"/>}</p>)", "<p><c xmlns:a=\"A\" a:x=\"1\"/></p>" },
        { NoPreserve + "serialize(<p>{<c xmlns:u=\"U\">t<d>u</d></c>}</p>)", "<p><c>t<d>u</d></c></p>" },
        // Content copied from a loaded document.
        { "let $c := <r>{doc('urn:walks')/d/a}</r> return string($c) || ' ' || string($c/a/b instance of element(*, xs:untyped))", "xy true" },
    };

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task A_constructor_gives_the_same_result(string query, string expected)
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<d xmlns:u=\"U\"><a>x<b>y</b></a></d>", "urn:walks");
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile(query);
        Assert.True(compiled.Success, string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<string>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(engine.CreateContext()))
            items.Add(item?.ToString() ?? "");
        Assert.Equal(expected, string.Join(" ", items));
    }
}
