using PhoenixmlDb.XQuery.Execution;
using Xunit;

namespace PhoenixmlDb.XQuery.Tests.Execution;

public class ExecutionTraceTests
{
    [Fact]
    public async Task TraceListener_ObservesOperatorsWithSourceLocations()
    {
        var engine = new QueryEngine();
        var compilation = engine.Compile("""
            for $x in (1 to 3)
            return $x + 1
            """);
        Assert.True(compilation.Success);
        using var context = engine.CreateContext();
        var locations = new List<(string Operator, int? Line)>();
        context.TraceListener = (op, _) => locations.Add((op.GetType().Name, op.Location?.Line));

        var results = new List<object?>();
        await foreach (var item in compilation.ExecutionPlan!.ExecuteAsync(context))
            results.Add(item);

        Assert.Equal(3, results.Count);
        Assert.NotEmpty(locations);
        Assert.Contains(locations, item => item.Line == 2);
    }

    [Fact]
    public async Task TraceListener_CanBlockAnOperator()
    {
        var engine = new QueryEngine();
        var compilation = engine.Compile("1 + 1");
        Assert.True(compilation.Success);
        using var context = engine.CreateContext();
        var resume = new ManualResetEventSlim();
        context.TraceListener = (_, _) => resume.Wait();
        var execution = Task.Run(async () =>
        {
            await foreach (var _ in compilation.ExecutionPlan!.ExecuteAsync(context)) { }
        });

        await Task.Delay(50);
        Assert.False(execution.IsCompleted);
        resume.Set();
        await execution.WaitAsync(TimeSpan.FromSeconds(5));
    }
}
