using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

public class FunctionDepthTests
{
    [Fact]
    public void TraceReportsNestedFunctionDepth()
    {
        var engine = new QueryEngine();
        var compilation = engine.Compile("""
            declare function local:f() { local:g() };
            declare function local:g() { 1 };
            local:f()
            """);
        Assert.True(compilation.Success);
        using var context = engine.CreateContext();
        var depths = new HashSet<int>();
        context.TraceListener = (_, ctx) => depths.Add(ctx.FunctionCallDepth);
        var values = compilation.ExecutionPlan!.ExecuteAsync(context).ToBlockingEnumerable().ToArray();
        Assert.NotEmpty(values);
        Assert.Contains(0, depths);
        Assert.Contains(1, depths);
    }
}
