using AwesomeAssertions;
using PhoenixmlDb.Core;
using PhoenixmlDb.XQuery.Ast;
using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

/// <summary>
/// A host's function that overrides the protected hook <c>XQueryFunction.IsUpdatingCore</c> to
/// return true is an updating function: a dynamic call of it is XUDY0038, and
/// <c>invoke updating</c> calls it (XQUF 3.0 §5.5, §7.11).
/// </summary>
public class HostUpdatingFunctionTests
{
    private sealed class HostUpdatingFunction : XQueryFunction
    {
        public int Calls { get; private set; }
        public override QName Name { get; } = new(NamespaceId.None, "host-update");
        protected override bool IsUpdatingCore => true;
        public override XdmSequenceType ReturnType => XdmSequenceType.Empty;
        public override IReadOnlyList<FunctionParameterDef> Parameters =>
            [new() { Name = new QName(NamespaceId.None, "n"), Type = XdmSequenceType.Integer }];
        public override ValueTask<object?> InvokeAsync(IReadOnlyList<object?> arguments, PhoenixmlDb.XQuery.Ast.ExecutionContext context)
        {
            Calls++;
            return ValueTask.FromResult<object?>(null);
        }
    }

    private static async Task<List<object?>> RunAsync(string query, HostUpdatingFunction function)
    {
        var store = new XdmDocumentStore();
        var engine = new QueryEngine(nodeProvider: store, documentResolver: store);
        var compiled = engine.Compile("declare variable $f external; " + query);
        compiled.Success.Should().BeTrue(string.Join("; ", compiled.Errors.Select(e => e.Message)));
        var context = engine.CreateContext();
        context.SetExternalVariable("f", function);
        var items = new List<object?>();
        await foreach (var item in compiled.ExecutionPlan!.ExecuteAsync(context))
            items.Add(item);
        return items;
    }

    [Fact]
    public void A_host_function_that_overrides_IsUpdatingCore_reads_as_updating()
        => new HostUpdatingFunction().IsUpdatingFunction.Should().BeTrue();

    [Fact]
    public async Task A_dynamic_call_of_a_host_updating_function_is_XUDY0038()
    {
        var function = new HostUpdatingFunction();

        var act = () => RunAsync("$f(1)", function);

        (await act.Should().ThrowAsync<XQueryRuntimeException>()).Which.ErrorCode.Should().Be("XUDY0038");
        function.Calls.Should().Be(0);
    }

    [Fact]
    public async Task Invoke_updating_calls_a_host_updating_function()
    {
        var function = new HostUpdatingFunction();

        (await RunAsync("invoke updating $f(1)", function)).Should().BeEmpty();

        function.Calls.Should().Be(1);
    }
}
