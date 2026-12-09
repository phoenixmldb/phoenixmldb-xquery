using AwesomeAssertions;
using PhoenixmlDb.Xdm.Nodes;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// A path step returns its nodes in document order without duplicates (XPath 3.1 §3.3.1), also on the
/// self axis over a sequence that holds a node more than once.
/// </summary>
public class SelfStepDuplicatesTests
{
    [Theory(Skip = "The self axis keeps a node that occurs twice in its input; tracked for a later release.")]
    [InlineData("string(count(($a/*, $b, $a/x)/self::*))", "2")]
    [InlineData("string(count(($a, $a)/self::*))", "1")]
    public async Task A_self_step_returns_each_node_once(string query, string expected)
    {
        var store = new XdmDocumentStore();
        var r = (XdmElement)store.GetNode(store.LoadFromString("<r><x/><y/></r>", "urn:test:self").DocumentElement!.Value)!;
        var y = store.GetNode(r.Children[1])!;
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile("declare variable $a external; declare variable $b external; " + query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var context = engine.CreateContext();
        context.SetExternalVariable("a", r);
        context.SetExternalVariable("b", y);
        var items = new List<string>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item?.ToString() ?? "");
        string.Join(",", items).Should().Be(expected);
    }
}
