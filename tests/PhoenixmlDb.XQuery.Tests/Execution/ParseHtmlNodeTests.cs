using AwesomeAssertions;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// fn:parse-html returns an XDM document node made in the query's store, as fn:parse-xml does, and with
/// no store that builds nodes raises phx:XPDY9004 (<see cref="NoNodeStoreTests"/>). It returned a
/// System.Xml.Linq.XDocument, with a store or without one.
/// </summary>
public class ParseHtmlNodeTests
{
    private const string Node = "parse-html returns an XDM document node made in the query's store";
    private const string NoStore = "parse-html with no store that builds nodes raises phx:XPDY9004";

    private static async Task<List<object?>> RunAsync(QueryEngine engine, string query)
    {
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<object?>();
        using var context = engine.CreateContext();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        return items;
    }

    private static QueryEngine WithStore()
    {
        var store = new XdmDocumentStore();
        return new QueryEngine(nodeProvider: store, documentResolver: store);
    }

    [Fact]
    public async Task With_a_node_store_parse_html_gives_a_document_node()
    {
        (await RunAsync(WithStore(), "parse-html('<p>x</p>')").ConfigureAwait(true))
            .Should().ContainSingle(Node).Which.Should().BeOfType<Xdm.Nodes.XdmDocument>(Node);
        (await RunAsync(WithStore(), "string(parse-html('<p>x</p>')//*:p)").ConfigureAwait(true))
            .Should().ContainSingle(Node).Which!.ToString().Should().Be("x", Node);
    }

    [Fact]
    public async Task With_no_node_store_parse_html_raises_XPDY9004()
    {
        var error = await Record.ExceptionAsync(() => RunAsync(new QueryEngine(), "parse-html('<p>x</p>')")).ConfigureAwait(true);
        var raised = error.Should().BeOfType<XQueryRuntimeException>(NoStore).Subject;
        raised.ErrorCode.Should().Be("XPDY9004", NoStore);
        raised.ErrorNamespaceUri.Should().Be(PhoenixmlDb.XQuery.Analysis.WellKnownNamespaces.PhxUri, NoStore);
    }

    [Fact]
    public async Task Parse_html_of_an_empty_string_is_the_empty_sequence()
        => (await RunAsync(WithStore(), "parse-html('')").ConfigureAwait(true))
            .Should().BeEmpty("parse-html of an empty string gives the empty sequence, as before");
}
