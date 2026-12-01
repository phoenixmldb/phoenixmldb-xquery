using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// <c>and</c> and <c>or</c> give an xs:boolean, from the effective boolean value of the whole of
/// each operand (XPath 3.1 §3.8, §2.4.3), the left operand first. The optimizer put an operand in
/// place of the expression, so a filter such as <c>[1 = 1 and 2]</c> selected by position, and
/// the operators read only the first item of each operand.
/// </summary>
public class LogicalOperatorValueTests
{
    private readonly XQueryFacade _facade = new();

    private const string Doc = "let $d := document { <r><a/><a/><a/></r> } return ";
    private const string Error = "error(QName('urn:test', 'left'), 'left first')";
    private const string NoValue = "Effective boolean value not defined for a sequence of two or more items";

    [Theory]
    // a literal operand: the result is the boolean, not the other operand
    [InlineData("(1 = 1) and 5", "true")]
    [InlineData("5 and (1 = 1)", "true")]
    [InlineData("(1 = 2) or 5", "true")]
    [InlineData("5 or (1 = 2)", "true")]
    [InlineData("() and (1 = 1)", "false")]
    // a node first: true, whatever follows it
    [InlineData("($d/r/a, 1) and (1 = 1)", "true")]
    // the left operand decides: the right one is not evaluated
    [InlineData("(1 = 2) and " + Error, "false")]
    [InlineData("(1 = 1) or " + Error, "true")]
    public async Task The_result_is_a_boolean(string expression, string expected)
        => (await _facade.EvaluateAsync($"{Doc}string({expression})")).Should().Be(expected);

    [Theory]
    [InlineData("(10, 20, 30)[(1 = 1) and 2]")]
    [InlineData("(10, 20, 30)[2 or (1 = 2)]")]
    [InlineData("$d/r/a[(1 = 1) and 2]")]
    [InlineData("$d/r/a[2 or (1 = 2)]")]
    public async Task A_filter_does_not_select_by_the_position_in_an_operand(string expression)
        => (await _facade.EvaluateAsync($"{Doc}count({expression})")).Should().Be("3");

    [Theory]
    [InlineData(Error + " and (1 = 2)")]
    [InlineData(Error + " or (1 = 1)")]
    public async Task A_literal_on_the_right_does_not_remove_the_left_operand(string expression)
    {
        var act = () => _facade.EvaluateAsync($"string({expression})");
        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("left first");
    }

    [Theory]
    [InlineData("(1, 2) and (1 = 1)")]
    [InlineData("(1 = 1) and (1, 2)")]
    [InlineData("('a', 'b') or (1 = 2)")]
    [InlineData("(1 = 2) or ('a', 'b')")]
    public async Task Several_items_that_do_not_start_with_a_node_are_FORG0006(string expression)
    {
        var act = () => _facade.EvaluateAsync($"string({expression})");
        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain(NoValue);
    }

    // A filter whose predicate reads only variables is evaluated with no async iterator.
    [Theory]
    [InlineData("$several and $several")]
    [InlineData("$none or $several")]
    public async Task Several_items_are_FORG0006_without_an_async_iterator(string predicate)
    {
        var act = () => _facade.EvaluateAsync($"let $several := (1, 2), $none := () return count((10, 20)[{predicate}])");
        (await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain(NoValue);
    }

    [Theory]
    [InlineData("$nodes and $nodes", "2")]
    [InlineData("$none and $several", "0")]
    public async Task The_value_is_the_same_without_an_async_iterator(string predicate, string expected)
        => (await _facade.EvaluateAsync(
            $"{Doc}let $nodes := ($d/r/a, 1), $several := (1, 2), $none := () return count((10, 20)[{predicate}])"))
            .Should().Be(expected);

    [Fact]
    public async Task An_update_changes_each_node_the_filter_selects()
    {
        var store = new XdmDocumentStore();
        store.LoadFromString("<r><a/><a/><a/></r>", "urn:test:d");
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);

        (await RunAsync(engine, "delete node doc('urn:test:d')/r/a[(1 = 1) and 2]")).Should().BeEmpty();

        (await RunAsync(engine, "count(doc('urn:test:d')/r/a)")).Should().Be("0");
    }

    // Kinds of node that a host or the XSLT engine can supply, which a query does not make.
    [Theory]
    [InlineData("text item")]
    [InlineData("XmlNode")]
    [InlineData("XNode")]
    public async Task Any_kind_of_node_first_makes_an_operand_true(string kind)
    {
        object node = kind switch
        {
            "text item" => new PhoenixmlDb.Xdm.TextNodeItem("t"),
            "XmlNode" => new System.Xml.XmlDocument().CreateElement("a"),
            _ => new System.Xml.Linq.XElement("a"),
        };
        var and = new BinaryOperatorNode
        {
            Operator = BinaryOperator.And,
            Left = new Operand([node, 1L]),
            Right = new Operand([true]),
        };
        using var context = new QueryExecutionContext(ContainerId.None);

        (await ValuesAsync(and, context)).Should().Equal(true);
        and.EvaluateSync(context).Should().Be(true);
    }

    [Fact]
    public async Task An_operand_that_starts_with_a_node_is_read_no_further()
    {
        var or = new BinaryOperatorNode
        {
            Operator = BinaryOperator.Or,
            Left = new Operand([new System.Xml.Linq.XElement("a")], failsAtEnd: true),
            Right = new Operand([false]),
        };
        using var context = new QueryExecutionContext(ContainerId.None);

        (await ValuesAsync(or, context)).Should().Equal(true);
    }

    [Fact]
    public async Task An_operand_is_read_no_further_than_a_second_item()
    {
        var or = new BinaryOperatorNode
        {
            Operator = BinaryOperator.Or,
            Left = new Operand([1L, 2L], failsAtEnd: true),
            Right = new Operand([true]),
        };
        using var context = new QueryExecutionContext(ContainerId.None);

        var act = async () => await ValuesAsync(or, context);
        (await act.Should().ThrowAsync<XQueryRuntimeException>()).Which.ErrorCode.Should().Be("FORG0006");
    }

    /// <summary>Gives fixed items on either route. With <c>failsAtEnd</c>, reading past them fails.</summary>
    private sealed class Operand(object?[] items, bool failsAtEnd = false) : PhysicalOperator
    {
        public override async IAsyncEnumerable<object?> ExecuteAsync(QueryExecutionContext context)
        {
            await Task.CompletedTask;
            foreach (var item in items)
                yield return item;
            if (failsAtEnd)
                throw new InvalidOperationException("read too far");
        }

        internal override bool SupportsSync => true;

        internal override object? EvaluateSync(QueryExecutionContext context)
            => items.Length == 1 ? items[0] : items;
    }

    private static async Task<List<object?>> ValuesAsync(PhysicalOperator plan, QueryExecutionContext context)
    {
        var values = new List<object?>();
        await foreach (var value in plan.ExecuteAsync(context))
            values.Add(value);
        return values;
    }

    private static async Task<string> RunAsync(QueryEngine engine, string query)
    {
        var compiled = engine.Compile(query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var items = new List<object?>();
        await foreach (var item in engine.ExecuteAsync(compiled.ExecutionPlan!))
            items.Add(item);
        return string.Join(" ", items.Select(i => i?.ToString()));
    }
}
